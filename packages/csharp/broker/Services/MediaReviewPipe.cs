using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace Broker.Services;

public sealed class MediaReviewPipe(IHttpClientFactory factory, IConfiguration configuration,
    ILogger<MediaReviewPipe> logger) : BackgroundService
{
    const int MaxFrameBytes = 2 * 1024 * 1024;
    const int MaxReplyBytes = 16 * 1024;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var name = configuration["GpuScheduling:ReviewPipe"] ?? "b4a-qwen4-review-v1";
        if (name.Length is < 1 or > 64 || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')) ||
            name is "." or ".." || name.Equals("anonymous", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Invalid media review pipe name.");

        while (!stoppingToken.IsCancellationRequested) {
            try {
                using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
                await pipe.WaitForConnectionAsync(stoppingToken);
                try {
                    await Serve(pipe, stoppingToken);
                } catch (Exception) when (!stoppingToken.IsCancellationRequested) {
                    // Close without returning engine errors, exception text or partial model output.
                    logger.LogDebug("Media review rejected or interrupted.");
                }
            } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
                return;
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                logger.LogWarning("Media review pipe unavailable.");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    async Task Serve(NamedPipeServerStream pipe, CancellationToken stoppingToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var header = new byte[4];
        await pipe.ReadExactlyAsync(header.AsMemory(0, 1), ct);
        if (header[0] > 1 || (OperatingSystem.IsWindows() && !LocalWindowsClient(pipe))) throw new InvalidDataException();
        bool video = header[0] == 1;
        var images = new byte[video ? 3 : 1][];
        for (int i = 0; i < images.Length; i++) {
            await pipe.ReadExactlyAsync(header, ct);
            int length = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (length is < 1 or > MaxFrameBytes) throw new InvalidDataException();
            images[i] = new byte[length];
            await pipe.ReadExactlyAsync(images[i], ct);
            ValidateFrame(images[i]);
        }

        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var disconnect = WatchDisconnect(pipe, timeout);
        try {
            ct.ThrowIfCancellationRequested();
            using var client = factory.CreateClient("qwen4-review");
            var reply = await MediaReviewPipeModel.Describe(client, video, images, ct);
            if (reply.Length is < 1 or > MaxReplyBytes) throw new InvalidDataException();
            BinaryPrimitives.WriteInt32LittleEndian(header, reply.Length);
            await pipe.WriteAsync(header, ct);
            await pipe.WriteAsync(reply, ct);
        } finally {
            await timeout.CancelAsync();
            await disconnect;
        }
    }

    // Windows also exposes named pipes over SMB. Reject network logons, including the same user.
    [SupportedOSPlatform("windows")]
    static bool LocalWindowsClient(NamedPipeServerStream pipe)
    {
        bool local = false;
        pipe.RunAsClient(() => {
            using var identity = WindowsIdentity.GetCurrent(ifImpersonating: true);
            local = identity?.Groups?.Contains(new SecurityIdentifier(WellKnownSidType.NetworkSid, null)) == false;
        });
        return local;
    }

    // v1 allows exactly one request. Extra input or a departing worker cancels queued inference.
    static async Task WatchDisconnect(Stream pipe, CancellationTokenSource timeout)
    {
        try {
            await pipe.ReadExactlyAsync(new byte[1], timeout.Token);
        } catch (OperationCanceledException) when (timeout.IsCancellationRequested) {
            return;
        } catch (IOException) { }
        await timeout.CancelAsync();
    }

    // Only the bounded, single-scan baseline JPEG envelope emitted by ReviewFrames.
    // No EXIF, comments, thumbnails, additional scans or concatenated images.
    static void ValidateFrame(ReadOnlySpan<byte> frame)
    {
        if (!frame.StartsWith((ReadOnlySpan<byte>)[0xff, 0xd8]) ||
            !frame.EndsWith((ReadOnlySpan<byte>)[0xff, 0xd9])) throw new InvalidDataException();
        bool dimensions = false;
        frame = frame[2..^2];
        while (frame.Length >= 4 && frame[0] == 0xff) {
            int size = BinaryPrimitives.ReadUInt16BigEndian(frame[2..]);
            if (size < 2 || size > frame.Length - 2) throw new InvalidDataException();
            var segment = frame.Slice(4, size - 2);
            byte marker = frame[1];
            frame = frame[(size + 2)..];
            switch (marker) {
                case 0xe0 when segment.Length == 14 && segment.StartsWith("JFIF\0"u8) && segment[^2] == 0 && segment[^1] == 0:
                case 0xdb: // quantization
                case 0xc4: // Huffman tables
                    break;
                case 0xc0 when !dimensions && segment.Length >= 6 && segment[0] == 8:
                    int height = BinaryPrimitives.ReadUInt16BigEndian(segment[1..]);
                    int width = BinaryPrimitives.ReadUInt16BigEndian(segment[3..]);
                    if ((long)height * width is < 1 or > 1_048_576) throw new InvalidDataException();
                    dimensions = true;
                    break;
                case 0xda when dimensions && !frame.IsEmpty:
                    int index;
                    while ((index = frame.IndexOf((byte)0xff)) >= 0) {
                        if (index + 1 >= frame.Length || frame[index + 1] != 0) throw new InvalidDataException();
                        frame = frame[(index + 2)..];
                    }
                    return;
                default: throw new InvalidDataException();
            }
        }
        throw new InvalidDataException();
    }
}
