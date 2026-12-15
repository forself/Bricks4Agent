using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BrokerCore.Contracts;
using MediaWorker;
using Xunit;
using Xunit.Abstractions;

namespace Integration.Tests.Api;

public class MediaReviewTests(ITestOutputHelper output)
{
    const string Marker = "never-send-this-prompt";
    static readonly string Ffmpeg = Environment.GetEnvironmentVariable("WORKER_Media__Review__FfmpegPath") ?? "ffmpeg";

    sealed class MediaFactAttribute : FactAttribute
    {
        public MediaFactAttribute(bool live = false)
        {
            if (live && Environment.GetEnvironmentVariable("B4A_MEDIA_REVIEW_SMOKE") != "1")
                Skip = "Set B4A_MEDIA_REVIEW_SMOKE=1 to test local Ollama with generated color blocks.";
            else if (!File.Exists(Ffmpeg) && !(Environment.GetEnvironmentVariable("PATH") ?? "")
                .Split(Path.PathSeparator).Any(dir => File.Exists(Path.Combine(dir, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg"))))
                Skip = "FFmpeg is required for pixel decoding.";
        }
    }

    sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }

    static HttpClient Client(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) =>
        new(new Handler(send)) { BaseAddress = new Uri("http://127.0.0.1/") };

    static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

    // Only this test adapter can drive a synthetic review without the Broker pipe.
    internal static HttpClient Reviewer(HttpClient model) => new(new Handler(async (request, ct) =>
    {
        var review = Assert.IsType<ReviewPipeHandler.Request>(request);
        var json = await Broker.Services.MediaReviewPipeModel.Describe(model, review.Video, review.Images, ct);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(json) };
    })) { BaseAddress = ReviewPipeHandler.Address, Timeout = TimeSpan.FromMinutes(5) };

    sealed class Job(bool video, byte[] source)
    {
        readonly Guid id = Guid.NewGuid();
        readonly string tag = Guid.NewGuid().ToString("N");
        public string FileName => tag + "_00001_." + (video ? "webm" : "png");
        public JsonElement Args => JsonSerializer.SerializeToElement(new { job_id = $"{id:N}.{tag}" });
        public int Views;
        public HttpClient Comfy(HttpStatusCode status = HttpStatusCode.OK, bool completed = true) => Client((request, _) => {
            var path = request.RequestUri!.PathAndQuery;
            if (path == "/history/" + id)
                return Task.FromResult(Json(new Dictionary<string, object> {
                    [id.ToString()] = new {
                        prompt = new object[] { 1, id, new Dictionary<string, object> {
                            ["4"] = new { inputs = new { prompt = Marker } },
                            ["10"] = new { class_type = video ? "SaveWEBM" : "SaveImage", inputs = new { filename_prefix = "b4a/" + tag } }
                        } },
                        outputs = new Dictionary<string, object> { ["10"] = new {
                            images = new[] { new { subfolder = "b4a", filename = FileName, type = "output" } }
                        } },
                        status = new { completed, status_str = completed ? "success" : "running", messages = new object[] {
                            new object[] { "execution_start", new { prompt_id = id, timestamp = 100 } },
                            new object[] { "execution_success", new { prompt_id = id, timestamp = 523 } }
                        } }
                    }
                }));
            Assert.Equal("/view?filename=" + FileName + "&subfolder=b4a&type=output", path);
            Interlocked.Increment(ref Views);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new ByteArrayContent(source) });
        });

        public async Task<JsonElement> Poll(MediaService service, CancellationToken ct = default)
        {
            var handler = new MediaHandler("media.status", service);
            var result = await handler.ExecuteAsync("test", "media_status", Args.GetRawText(), "", ct);
            Assert.True(result.Success);
            return JsonSerializer.Deserialize<JsonElement>(result.ResultPayload!);
        }

        public async Task<JsonElement> Finish(MediaService service, int seconds = 15)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
            while (true) {
                var result = await Poll(service, timeout.Token);
                if (result.GetProperty("status").GetString() != "running") return result;
                Assert.Equal("reviewing", result.GetProperty("phase").GetString());
                Assert.Equal(2, result.EnumerateObject().Count());
                await Task.Delay(seconds > 15 ? 500 : 15, timeout.Token);
            }
        }

        public string Check(JsonElement result)
        {
            Assert.Equal("completed", result.GetProperty("status").GetString());
            Assert.Equal("b4a/" + FileName, result.GetProperty("artifact").GetString());
            Assert.Equal(video ? "video/webm" : "image/png", result.GetProperty("mime_type").GetString());
            Assert.Equal(423, result.GetProperty("generation_ms").GetInt32());
            var review = result.GetProperty("review");
            Assert.Equal(4, review.EnumerateObject().Count());
            Assert.Equal(video ? 3 : 1, review.GetProperty("frame_count").GetInt32());
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(source)), review.GetProperty("source_sha256").GetString());
            Assert.Equal("qwen4:35b-a3b-q4_K_M", review.GetProperty("model").GetString());
            var text = review.GetProperty("description").GetString()!;
            var observation = MediaObservation.Parse(text, video ? "video" : "image");
            Assert.NotNull(observation);
            Assert.Equal($"主體：{observation.Subject}\n場景：{observation.Scene}\n動作：{observation.Action}", text);
            if (!video) Assert.Equal("不適用", observation.Action);
            return text;
        }
    }

    // No production media or files. The video is red, green, blue in three consecutive segments.
    static Task<byte[]> Source(bool video) => video
        ? RunFfmpeg(null, "-f", "lavfi", "-i",
            "color=red:s=96x64:r=8:d=1[r];color=lime:s=96x64:r=8:d=1[g];color=blue:s=96x64:r=8:d=1[b];[r][g][b]concat=n=3:v=1:a=0",
            "-metadata", "title=" + Marker, "-c:v", "libvpx-vp9", "-threads", "1", "-f", "webm", "pipe:1")
        : RunFfmpeg(null, "-f", "lavfi", "-i", "color=red:s=96x64", "-frames:v", "1", "-c:v", "png", "-threads", "1",
            "-f", "image2pipe", "pipe:1");

    static async Task<byte[]> RunFfmpeg(byte[]? input, params string[] args)
    {
        var start = new ProcessStartInfo(Ffmpeg) {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardInput = true,
            ArgumentList = { "-nostdin", "-loglevel", "error" }
        };
        foreach (var item in args) start.ArgumentList.Add(item);
        using var p = Process.Start(start)!;
        using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var stop = timer.Token.Register(() => p.Kill());
        using var data = new MemoryStream();
        var read = p.StandardOutput.BaseStream.CopyToAsync(data, timer.Token);
        if (input != null) await p.StandardInput.BaseStream.WriteAsync(input, timer.Token);
        p.StandardInput.Close();
        await Task.WhenAll(read, p.WaitForExitAsync(timer.Token));
        Assert.Equal(0, p.ExitCode);
        return data.ToArray();
    }

    [MediaFact]
    public async Task PollsShareOneReviewOfActualPixelsWithoutPromptOrMetadata()
    {
        foreach (var video in new[] { false, true }) {
            var source = await Source(video);
            if (video) Assert.Contains(Marker, Encoding.Latin1.GetString(source));
            var job = new Job(video, source);
            using var comfy = job.Comfy();
            var chat = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int calls = 0;
            using var ollama = Client(async (req, ct) => {
                if (req.RequestUri!.AbsolutePath == "/api/show") return Json(new { capabilities = new[] { "vision" } });
                Assert.Equal("/api/chat", req.RequestUri.AbsolutePath);
                Interlocked.Increment(ref calls);
                chat.TrySetResult((await req.Content!.ReadFromJsonAsync<JsonObject>(ct))!);
                await release.Task.WaitAsync(ct);
                var content = JsonSerializer.Serialize(new {
                    subject = "紅色色塊", scene = "未辨識", action = video ? "紅轉綠轉藍" : "不適用"
                });
                return Json(new { done = true, message = new { content } });
            });
            using var shutdown = new CancellationTokenSource();
            using var reviewer = Reviewer(ollama);
            var service = new MediaService(comfy, reviewer, ffmpegPath: Ffmpeg, stopping: shutdown.Token);
            try {
                using var poll = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var first = await job.Poll(service, poll.Token).WaitAsync(poll.Token);
                Assert.Equal("reviewing", first.GetProperty("phase").GetString());
                poll.Cancel();
                var body = await chat.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var concurrent = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => job.Poll(service)));
                Assert.All(concurrent, status => Assert.Equal(first.GetRawText(), status.GetRawText()));
                Assert.DoesNotContain(Marker, body.ToJsonString());
                Assert.DoesNotContain(job.FileName, body.ToJsonString());
                Assert.Equal("qwen4:35b-a3b-q4_K_M", body["model"]!.ToString());
                var schema = body["format"]!.AsObject();
                Assert.False(schema["additionalProperties"]!.GetValue<bool>());
                string[] fields = ["subject", "scene", "action"];
                Assert.Equal(fields, schema["required"]!.Deserialize<string[]>());
                var properties = schema["properties"]!.AsObject();
                Assert.Equal(fields, properties.Select(p => p.Key));
                foreach (var key in fields) {
                    var slot = properties[key]!;
                    Assert.Equal("string", slot["type"]!.GetValue<string>());
                    if (!video && key == "action") Assert.Equal("不適用", Assert.Single(slot["enum"]!.AsArray())!.GetValue<string>());
                    else {
                        Assert.Equal(1, slot["minLength"]!.GetValue<int>());
                        Assert.Equal(100, slot["maxLength"]!.GetValue<int>());
                    }
                }
                var messages = body["messages"]!.AsArray();
                Assert.Equal(2, messages.Count);
                Assert.Contains("繁體中文", messages[0]!["content"]!.ToString());
                var images = messages[1]!["images"]!.AsArray();
                Assert.Equal(video ? 3 : 1, images.Count);
                for (int i = 0; i < images.Count; i++) {
                    var jpg = Convert.FromBase64String(images[i]!.GetValue<string>());
                    Assert.DoesNotContain(Marker, Encoding.Latin1.GetString(jpg));
                    var rgb = await RunFfmpeg(jpg, "-f", "mjpeg", "-i", "pipe:0", "-vf", "scale=1:1", "-frames:v", "1",
                        "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1");
                    Assert.Equal(3, rgb.Length);
                    Assert.True(rgb[i] > 200 && rgb[(i+1)%3] < 50 && rgb[(i+2)%3] < 50);
                }
                release.SetResult();
                var completed = await job.Finish(service);
                Assert.Equal("主體：紅色色塊\n場景：未辨識\n動作：" + (video ? "紅轉綠轉藍" : "不適用"), job.Check(completed));
                Assert.Equal(completed.GetRawText(), (await job.Poll(service)).GetRawText());
                Assert.Equal(1, calls);
                Assert.Equal(1, job.Views);
            } finally { shutdown.Cancel(); }
        }
    }

    static async Task CheckFailure(Job job, MediaService service)
    {
        var result = await job.Finish(service);
        Assert.Equal("failed", result.GetProperty("status").GetString());
        Assert.Equal("review_failed", result.GetProperty("error").GetString());
        Assert.Equal(2, result.EnumerateObject().Count());
        Assert.Equal(result.GetRawText(), (await job.Poll(service)).GetRawText());
        Assert.Equal(1, job.Views);
    }

    [Fact]
    public async Task PartialHistoryIsNotReviewed()
    {
        var job = new Job(false, []);
        using var comfy = job.Comfy(completed: false);
        var status = await job.Poll(new MediaService(comfy));
        Assert.Equal("running", status.GetProperty("status").GetString());
        Assert.Single(status.EnumerateObject());
        Assert.Equal(0, job.Views);
    }

    [MediaFact]
    public async Task TwoFramesCannotBeRepeatedToSatisfyVideoReview()
    {
        var source = await RunFfmpeg(null, "-f", "lavfi", "-i", "color=red:s=96x64:r=2:d=1",
            "-c:v", "libvpx-vp9", "-threads", "1", "-f", "webm", "pipe:1");
        var job = new Job(true, source);
        using var comfy = job.Comfy();
        int calls = 0;
        using var ollama = Client((_, _) => { calls++; throw new InvalidOperationException(); });
        using var reviewer = Reviewer(ollama);
        await CheckFailure(job, new MediaService(comfy, reviewer, ffmpegPath: Ffmpeg));
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.Redirect)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.OK)]
    public async Task MissingOrInvalidSourceNeverReachesOllama(HttpStatusCode status)
    {
        var job = new Job(false, Encoding.ASCII.GetBytes(Marker));
        using var comfy = job.Comfy(status);
        int calls = 0;
        using var ollama = Client((_, _) => { calls++; throw new InvalidOperationException(); });
        using var reviewer = Reviewer(ollama);
        await CheckFailure(job, new MediaService(comfy, reviewer));
        Assert.Equal(0, calls);
    }

    [MediaFact]
    public async Task InvalidModelOrReplyCannotDeliverOrRetry()
    {
        var source = await Source(false);
        foreach (var mode in new[] { "no_vision", "remote", "http_error", "redirect", "undone", "truncated", "json" }) {
            var job = new Job(false, source);
            using var comfy = job.Comfy();
            int chats = 0;
            using var ollama = Client((req, _) => {
                if (req.RequestUri!.AbsolutePath == "/api/show") return Task.FromResult(Json(new {
                    capabilities = new[] { mode == "no_vision" ? "completion" : "vision" },
                    remote_host = mode == "remote" ? "https://example.invalid/" : null
                }));
                chats++;
                var content = mode == "json" ? Marker : """{"subject":"紅色","scene":"色塊","action":"不適用"}""";
                var reply = Json(new { done = mode != "undone", done_reason = mode == "truncated" ? "length" : "stop",
                    message = new { content } });
                if (mode == "http_error") reply.StatusCode = HttpStatusCode.InternalServerError;
                if (mode == "redirect") reply.StatusCode = HttpStatusCode.Redirect;
                return Task.FromResult(reply);
            });
            using var reviewer = Reviewer(ollama);
            await CheckFailure(job, new MediaService(comfy, reviewer, ffmpegPath: Ffmpeg));
            Assert.Equal(mode is "no_vision" or "remote" ? 0 : 1, chats);
        }
    }

    static HttpClient ModelReply(string content) => Client((req, _) => Task.FromResult(
        req.RequestUri!.AbsolutePath == "/api/show"
            ? Json(new { capabilities = new[] { "vision" } })
            : Json(new { done = true, message = new { content } })));

    [MediaFact]
    public async Task RejectsFreeTextWrongOrderDuplicateExtraMissingAndNonStringFields()
    {
        var source = await Source(false);
        foreach (var content in new[] {
            """{"description":"主體：紅色\n場景：色塊\n動作：不適用"}""",
            """{"scene":"色塊","subject":"紅色","action":"不適用"}""",
            """{"subject":"紅色","\u0073ubject":"藍色","scene":"色塊","action":"不適用"}""",
            """{"subject":"紅色","scene":"色塊","action":"不適用","score":0.99}""",
            """{"subject":"紅色","scene":"色塊"}""",
            """{"subject":"紅色","scene":null,"action":"不適用"}""",
            """{"subject":["紅色","藍色"],"scene":"色塊","action":"不適用"}""",
            """{"subject":"紅色","scene":"色塊","action":"移動"}""",
            """{"subject":"紅色","scene":"不適用","action":"不適用"}"""
        }) {
            var job = new Job(false, source);
            using var comfy = job.Comfy();
            using var ollama = ModelReply(content);
            using var reviewer = Reviewer(ollama);
            await CheckFailure(job, new MediaService(comfy, reviewer, ffmpegPath: Ffmpeg));
        }
    }

    [MediaFact]
    public async Task RejectsInvalidPhrasesIncludingEscapedSeparatorsControlsAndLabels()
    {
        var source = await Source(false);
        var bad = new[] {
            "", " ", " 紅色", "紅色 ", new string('紅', 101), "紅色\n場景：藍色", "紅\r藍", "紅\t藍",
            "紅\u0000藍", "紅\u200b藍", "紅\u202e藍", "紅\u2028藍", "紅\u2029藍",
            "- 紅色", "1) 紅色 2) 藍色", "主體為紅色", "這是一張紅色圖片"
        };
        foreach (var subject in bad.Concat("：:，,、。！？!?；;|".Select(c => $"紅{c}藍"))) {
            var job = new Job(false, source);
            using var comfy = job.Comfy();
            using var ollama = ModelReply(JsonSerializer.Serialize(new { subject, scene = "色塊", action = "不適用" }));
            using var reviewer = Reviewer(ollama);
            await CheckFailure(job, new MediaService(comfy, reviewer, ffmpegPath: Ffmpeg));
        }
    }

    [MediaFact]
    public async Task VideoAllowsUnknownAndBoundaryLengthButNotImageActionOrInjectedText()
    {
        var source = await Source(true);
        var subject = new string('紅', 100);
        foreach (var action in new[] { "不適用", "移動\n主體：紅色", "未辨識" }) {
            var job = new Job(true, source);
            using var comfy = job.Comfy();
            using var ollama = ModelReply(JsonSerializer.Serialize(new { subject, scene = "無", action }));
            using var reviewer = Reviewer(ollama);
            var service = new MediaService(comfy, reviewer, ffmpegPath: Ffmpeg);
            if (action == "未辨識")
                Assert.Equal($"主體：{subject}\n場景：未辨識\n動作：未辨識", job.Check(await job.Finish(service)));
            else await CheckFailure(job, service);
        }
    }

    [MediaFact(live: true)]
    public async Task LocalOllamaDescribesSyntheticColors()
    {
        // This opt-in model-only smoke test deliberately bypasses the Broker.
        using var ollama = new HttpClient(new HttpClientHandler {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false
        }) {
            BaseAddress = new Uri("http://127.0.0.1:11434/"),
            Timeout = TimeSpan.FromMinutes(5), MaxResponseContentBufferSize = 4 * 1024 * 1024
        };
        foreach (var video in new[] { false, true }) {
            var job = new Job(video, await Source(video));
            using var comfy = job.Comfy();
            using var reviewer = Reviewer(ollama);
            var service = new MediaService(comfy, reviewer, ffmpegPath: Ffmpeg);
            var description = job.Check(await job.Finish(service, 370));
            output.WriteLine("{0}:\n{1}", video ? "video" : "image", description);
            Assert.Contains("紅", description);
            if (video) Assert.Matches(@"動作：.*紅.*綠.*藍", description);
        }
    }
}
