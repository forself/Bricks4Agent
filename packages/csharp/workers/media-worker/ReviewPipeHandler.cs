using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net;
using System.Security.Principal;

namespace MediaWorker;

// HttpClient is the MediaService injection point, not the wire protocol. No HTTP request,
// headers, prompt, filename or model selection is serialized to the pipe.
internal sealed class ReviewPipeHandler : HttpMessageHandler
{
    internal static readonly Uri Address = new("pipe://media-review/");
    internal const int MaxReplyBytes = 16 * 1024;
    const int MaxFrameBytes = 2 * 1024 * 1024;
    readonly string name;

    internal ReviewPipeHandler(string? pipeName)
    {
        name = pipeName ?? "b4a-qwen4-review-v1";
        if (name.Length is < 1 or > 64 || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')) ||
            name is "." or ".." || name.Equals("anonymous", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Invalid media review pipe name.", nameof(pipeName));
    }

    internal sealed class Request(bool video, byte[][] images) : HttpRequestMessage(HttpMethod.Post, Address)
    {
        public bool Video { get; } = video;
        public byte[][] Images { get; } = images;
    }

    internal static async Task<HttpResponseMessage> Review(HttpClient client, bool video, byte[][] images, CancellationToken ct)
    {
        using var request = new Request(video, images);
        return await client.SendAsync(request, ct);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request is not Request review || review.Images.Length != (review.Video ? 3 : 1) ||
            review.Images.Any(image => image.Length is < 1 or > MaxFrameBytes)) throw new InvalidDataException();

        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(5000, ct);

        // v1: video byte, then one or three length-prefixed JPEGs. One bounded JSON reply.
        var header = new byte[4];
        header[0] = review.Video ? (byte)1 : (byte)0;
        await pipe.WriteAsync(header.AsMemory(0, 1), ct);
        foreach (var image in review.Images) {
            BinaryPrimitives.WriteInt32LittleEndian(header, image.Length);
            await pipe.WriteAsync(header, ct);
            await pipe.WriteAsync(image, ct);
        }
        await pipe.ReadExactlyAsync(header, ct);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 1 or > MaxReplyBytes) throw new InvalidDataException();
        var body = new byte[length];
        await pipe.ReadExactlyAsync(body, ct);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
    }
}
