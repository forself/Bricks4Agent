using System.Diagnostics;

namespace MediaWorker;

internal static class ReviewFrames
{
    const int MaxVideoFrames = 24 * 10; // The H3 workflow emits 24 fps after trimming.

    internal static async Task<byte[][]> Extract(string executable, byte[] source, bool video, CancellationToken ct)
    {
        byte[] magic = video ? [0x1a, 0x45, 0xdf, 0xa3] : [137, 80, 78, 71, 13, 10, 26, 10];
        if (!source.AsSpan().StartsWith(magic)) throw new InvalidDataException();

        // No file names, URLs or media metadata are interpreted as command arguments.
        var start = new ProcessStartInfo(executable) {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = {
                "-nostdin", "-hide_banner", "-loglevel", "error", "-xerror",
                "-max_alloc", "33554432", "-max_pixels", "1048576", "-threads", "1",
                "-protocol_whitelist", "pipe", "-f", video ? "matroska" : "png_pipe",
                "-c:v", video ? "vp9" : "png", "-i", "pipe:0",
                "-map", "0:v:0", "-an", "-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1",
                "-frames:v", video ? (MaxVideoFrames + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) : "2",
                "-fps_mode", "passthrough",
                "-c:v", "mjpeg", "-threads", "1", "-q:v", "3", "-flags:v", "+bitexact",
                "-f", "image2pipe", "pipe:1"
            }
        };
        start.Environment.Remove("FFREPORT");
        foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("WORKER_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var process = Process.Start(start) ?? throw new InvalidOperationException();
        using var stop = timeout.Token.Register(() => {
            try { process.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        });
        var input = WriteInput(process.StandardInput.BaseStream, source, timeout.Token);
        var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
        using var output = new MemoryStream();
        try {
            var buffer = new byte[65536];
            int count;
            while ((count = await process.StandardOutput.BaseStream.ReadAsync(buffer, timeout.Token)) > 0) {
                if (output.Length + count > 32 * 1024 * 1024) throw new InvalidDataException();
                output.Write(buffer, 0, count);
            }
            await process.WaitForExitAsync(timeout.Token);
        } finally {
            if (!process.HasExited) timeout.Cancel();
            await Task.WhenAll(input, errors);
        }
        if (process.ExitCode != 0) throw new InvalidDataException();
        return Sample(output.GetBuffer().AsSpan(0, (int)output.Length), video);
    }

    static async Task WriteInput(Stream pipe, byte[] source, CancellationToken ct)
    {
        using (pipe) await pipe.WriteAsync(source, ct);
    }

    static byte[][] Sample(ReadOnlySpan<byte> encoded, bool video)
    {
        // Split only our metadata-free MJPEG stream, not the untrusted source.
        // Use decoded frame indices so missing or inaccurate WebM duration tags do not affect sampling.
        var frames = new List<Range>();
        int start = 0;
        while (start < encoded.Length) {
            if (!encoded[start..].StartsWith((ReadOnlySpan<byte>)[0xff, 0xd8])) throw new InvalidDataException();
            int end = encoded[start..].IndexOf((ReadOnlySpan<byte>)[0xff, 0xd9]);
            if (end < 0) throw new InvalidDataException();
            end += start + 2;
            frames.Add(start..end);
            start = end;
        }
        if (video ? frames.Count is < 3 or > MaxVideoFrames : frames.Count != 1) throw new InvalidDataException();
        return video
            ? [encoded[frames[0]].ToArray(), encoded[frames[frames.Count / 2]].ToArray(), encoded[frames[^1]].ToArray()]
            : [encoded[frames[0]].ToArray()];
    }
}
