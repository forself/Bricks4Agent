using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Http.Json;
using System.Security.Principal;
using System.Text.Json;
using Broker.Services;
using MediaWorker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Integration.Tests.Api;

public class MediaReviewPipeTests
{
    static readonly string Ffmpeg = Environment.GetEnvironmentVariable("WORKER_Media__Review__FfmpegPath") ?? "ffmpeg";
    const string Marker = "private-test-value";

    sealed class PixelFactAttribute : FactAttribute
    {
        public PixelFactAttribute()
        {
            if (!File.Exists(Ffmpeg) && !(Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                .Any(dir => File.Exists(Path.Combine(dir, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg"))))
                Skip = "FFmpeg required for pixel decoding.";
        }
    }

    sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            send(request, ct);
    }

    static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

    sealed class Factory(string mode = "ok") : IHttpClientFactory
    {
        public readonly ConcurrentQueue<(string Path, string Body)> Requests = new();
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public HttpClient CreateClient(string name)
        {
            Assert.Equal("qwen4-review", name);
            return new HttpClient(new Handler(Send)) { BaseAddress = new Uri("http://127.0.0.1:11434/") };
        }

        async Task<HttpResponseMessage> Send(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Null(request.Headers.Authorization);
            var path = request.RequestUri!.PathAndQuery;
            var body = await request.Content!.ReadAsStringAsync(ct);
            Requests.Enqueue((path, body));
            if (path == "/api/show")
                return Json(new { capabilities = new[] { mode == "text" ? "completion" : "vision" },
                    remote_model = mode == "remote" ? Marker : null });
            Assert.Equal("/api/chat", path);
            if (mode == "wait") {
                Started.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, ct); }
                finally { Cancelled.TrySetResult(); }
            }
            using var doc = JsonDocument.Parse(body);
            bool video = doc.RootElement.GetProperty("messages")[1].GetProperty("images").GetArrayLength() == 3;
            var content = mode switch {
                "duplicate" => """{"subject":"紅色","subject":"藍色","scene":"無","action":"不適用"}""",
                "oversize" => new string('x', 4 * 1024 * 1024),
                _ => JsonSerializer.Serialize(new { subject = "紅色", scene = "無", action = video ? "靜止" : "不適用" })
            };
            return Json(new { done = true, done_reason = mode == "truncated" ? "length" : "stop",
                message = new { content, thinking = Marker }, private_metadata = Marker });
        }
    }

    static MediaReviewPipe Server(string name, Factory factory)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["GpuScheduling:ReviewPipe"] = name
        }).Build();
        return new MediaReviewPipe(factory, config, NullLogger<MediaReviewPipe>.Instance);
    }

    static NamedPipeClientStream Client(string name) => new(".", name, PipeDirection.InOut,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);

    // A synthetic 96x64 red MJPEG frame lets wire-level tests run without FFmpeg.
    static byte[] ImageRequest()
    {
        var jpeg = Convert.FromBase64String(
            "/9j/4AAQSkZJRgABAgAAAQABAAD/2wBDAAgGBgcGBwgICAgICAkJCQoKCgkJCQkKCgoKCgoMDAwKCgoKCgoKDAwMDA0ODQ0NDA0ODg8PDxISEREVFRUZGR//" +
            "xABNAAEBAAAAAAAAAAAAAAAAAAAABgEBAQEAAAAAAAAAAAAAAAAAAAYHEAEAAAAAAAAAAAAAAAAAAAAAEQEAAAAAAAAAAAAAAAAAAAAA/8AAEQgAQABgAwEiAAIRAAMRAP/a" +
            "AAwDAQACEQMRAD8AiwEm38AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAB/9k=");
        byte[] request = [0, 0, 0, 0, 0, .. jpeg];
        BinaryPrimitives.WriteInt32LittleEndian(request.AsSpan(1), jpeg.Length);
        return request;
    }

    [Fact]
    public async Task ClientAcceptsNeitherRemoteNamesNorProxyRequests()
    {
        foreach (var name in new[] { "", "..", @"\\host\pipe\test", "/tmp/test", "http://example.invalid/", new string('a', 65) })
            Assert.Throws<ArgumentException>(() => MediaService.CreateReviewPipeClient(name));

        using var client = MediaService.CreateReviewPipeClient($"review-{Guid.NewGuid():N}");
        await Assert.ThrowsAsync<InvalidDataException>(() => client.PostAsJsonAsync("http://example.invalid/api/chat",
            new { model = "other", prompt = Marker, tools = new[] { "tool" } }));
    }

    [Fact]
    public async Task RejectsMalformedRequestsBeforeInferenceAndReturnsOnlyReviewData()
    {
        var name = $"review-{Guid.NewGuid():N}";
        var factory = new Factory();
        using var server = Server(name, factory);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        await server.StartAsync(ct);
        try {
            byte[][] malformed = [
                [2], [0, 0, 0, 0, 0], [0, 1, 0, 32, 0], [0, 255, 255, 255, 255],
                [0, 4, 0, 0, 0, 0xff, 0xd8, 0xff, 0xd9], """{"model":"other","tools":[]}"""u8.ToArray()
            ];
            foreach (var bytes in malformed) {
                using var bad = Client(name);
                await bad.ConnectAsync(3000, ct);
                // A rejected header can close the connection before the rest of the write completes.
                await Assert.ThrowsAnyAsync<IOException>(async () => {
                    await bad.WriteAsync(bytes, ct);
                    await bad.ReadExactlyAsync(new byte[1], ct);
                });
            }
            Assert.Empty(factory.Requests);

            using var pipe = Client(name);
            await pipe.ConnectAsync(3000, ct);
            await pipe.WriteAsync(ImageRequest(), ct);
            var header = new byte[4];
            await pipe.ReadExactlyAsync(header, ct);
            int size = BinaryPrimitives.ReadInt32LittleEndian(header);
            Assert.InRange(size, 1, 16 * 1024);
            var body = new byte[size];
            await pipe.ReadExactlyAsync(body, ct);
            using var reply = JsonDocument.Parse(body);
            Assert.DoesNotContain(Marker, reply.RootElement.GetRawText());
            Assert.True(reply.RootElement.GetProperty("done").GetBoolean());
            Assert.Equal(2, factory.Requests.Count);
        } finally { await server.StopAsync(default); }
    }

    [Fact]
    public async Task DisconnectCancelsOutstandingModelCall()
    {
        var name = $"review-{Guid.NewGuid():N}";
        var factory = new Factory("wait");
        using var server = Server(name, factory);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        await server.StartAsync(ct);
        try {
            using (var pipe = Client(name)) {
                await pipe.ConnectAsync(3000, ct);
                await pipe.WriteAsync(ImageRequest(), ct);
                await factory.Started.Task.WaitAsync(ct);
            }
            await factory.Cancelled.Task.WaitAsync(ct);
        } finally { await server.StopAsync(default); }
    }

    static async Task<byte[]> Pixels(bool video)
    {
        var start = new ProcessStartInfo(Ffmpeg) {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            ArgumentList = { "-nostdin", "-loglevel", "error", "-f", "lavfi", "-i", "color=red:s=16x16",
                "-frames:v", video ? "3" : "1", "-c:v", video ? "libvpx-vp9" : "png", "-threads", "1",
                "-f", video ? "webm" : "image2pipe", "pipe:1" }
        };
        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stop = timeout.Token.Register(() => process.Kill());
        using var data = new MemoryStream();
        await process.StandardOutput.BaseStream.CopyToAsync(data, timeout.Token);
        await process.WaitForExitAsync(timeout.Token);
        Assert.Equal(0, process.ExitCode);
        return data.ToArray();
    }

    static async Task<JsonElement> Review(HttpClient review, byte[] pixels, bool video)
    {
        var id = Guid.NewGuid();
        var tag = Guid.NewGuid().ToString("N");
        var file = tag + "_00001_." + (video ? "webm" : "png");
        using var comfy = new HttpClient(new Handler((request, _) => Task.FromResult(
            request.RequestUri!.AbsolutePath == "/view"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(pixels) }
                : Json(new Dictionary<string, object> { [id.ToString()] = new {
                    prompt = new object[] { 1, id, new Dictionary<string, object> {
                        ["10"] = new { inputs = new { filename_prefix = "b4a/" + tag, prompt = Marker } }
                    } },
                    outputs = new Dictionary<string, object> { ["10"] = new {
                        images = new[] { new { filename = file, subfolder = "b4a" } }
                    } }
                } })))) { BaseAddress = new Uri("http://127.0.0.1/") };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var service = new MediaService(comfy, review, ffmpegPath: Ffmpeg, stopping: timeout.Token);
        var args = JsonSerializer.SerializeToElement(new { job_id = $"{id:N}.{tag}" });
        while (true) {
            var result = JsonSerializer.SerializeToElement(await service.Status(args, timeout.Token));
            if (result.GetProperty("status").GetString() != "running") return result;
            await Task.Delay(15, timeout.Token);
        }
    }

    [PixelFact]
    public async Task PipeUsesExactlyTheFixedImageAndVideoTemplatesAndWorkerValidation()
    {
        var name = $"review-{Guid.NewGuid():N}";
        var factory = new Factory();
        using var server = Server(name, factory);
        using var pipe = MediaService.CreateReviewPipeClient(name);
        pipe.DefaultRequestHeaders.Authorization = new("Bearer", Marker);
        await server.StartAsync(default);
        try {
            var reference = new Factory();
            using var model = reference.CreateClient("qwen4-review");
            using var injected = MediaReviewTests.Reviewer(model);
            foreach (bool video in new[] { false, true }) {
                var pixels = await Pixels(video);
                var expected = await Review(injected, pixels, video);
                var result = await Review(pipe, pixels, video);
                Assert.Equal("completed", result.GetProperty("status").GetString());
                Assert.Equal(expected.GetProperty("review").GetRawText(), result.GetProperty("review").GetRawText());
                Assert.DoesNotContain(Marker, result.GetRawText());
            }
            Assert.Equal(4, factory.Requests.Count);
            Assert.True(reference.Requests.SequenceEqual(factory.Requests));
            Assert.All(factory.Requests, r => Assert.DoesNotContain(Marker, r.Body));
        } finally { await server.StopAsync(default); }
    }

    [PixelFact]
    public async Task RejectsRemoteTextOnlyTruncatedOversizedAndDuplicateReplies()
    {
        var pixels = await Pixels(false);
        foreach (var mode in new[] { "remote", "text", "truncated", "oversize", "duplicate" }) {
            var name = $"review-{Guid.NewGuid():N}";
            var factory = new Factory(mode);
            using var server = Server(name, factory);
            using var pipe = MediaService.CreateReviewPipeClient(name);
            await server.StartAsync(default);
            try {
                var result = await Review(pipe, pixels, false);
                Assert.Equal("""{"status":"failed","error":"review_failed"}""", result.GetRawText());
                Assert.Equal(mode is "remote" or "text" ? 1 : 2, factory.Requests.Count);
            } finally { await server.StopAsync(default); }
        }
    }
}
