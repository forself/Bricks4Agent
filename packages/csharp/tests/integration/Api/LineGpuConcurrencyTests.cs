using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Broker.Services;
using BrokerCore.Contracts;
using BrokerCore.Services;
using Integration.Tests.Fixtures;
using LineWorker;
using MediaProposalWorker;
using MediaWorker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using WorkerSdk;
using Xunit.Abstractions;

namespace Integration.Tests.Api;

public sealed class LineGpuConcurrencyTests(ITestOutputHelper output)
{
    private const string Ollama = "http://127.0.0.1:11434";
    private const string Model = "qwen4:35b-a3b-q4_K_M";
    private static readonly string Brief = Environment.GetEnvironmentVariable("B4A_GPU_SCENARIO") == "flight"
        ? "飛機，天空，飛行" : "帆船，海面，航行";
    private const string Question = "法國的首都是什麼";
    private readonly string lineId = "U" + Guid.NewGuid().ToString("N");
    private readonly string user = "gpu-" + Guid.NewGuid().ToString("N")[..16];
    private readonly Stopwatch clock = Stopwatch.StartNew();

    private sealed class LiveFactAttribute : FactAttribute
    {
        public LiveFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("B4A_GPU_LIVE") != "1")
                Skip = "Requires B4A_GPU_LIVE=1, local ComfyUI, Ollama, FFmpeg and ffprobe.";
        }
    }

    private void Report(string stage, string status, object? detail = null) =>
        output.WriteLine("B4A_GPU_LIVE " + JsonSerializer.Serialize(new
        {
            utc_ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), elapsed_ms = clock.ElapsedMilliseconds,
            stage, status, detail
        }));

    private sealed class LiveHost(LiveDispatcher worker, ChatObserver observer, string root, string ffmpeg, string pipe)
        : BrokerAuthorizationFixture(true, services =>
        {
            services.AddSingleton<IExecutionDispatcher>(worker);
            services.AddHttpClient("high-level-llm").SetHandlerLifetime(Timeout.InfiniteTimeSpan)
                .AddHttpMessageHandler(() => observer);
            services.AddHttpClient("qwen4-review").AddHttpMessageHandler(() => new ReviewObserver(observer));
        }, new Dictionary<string, string?>
        {
            ["LineMedia:Enabled"] = "true", ["LineMedia:OutputRoot"] = root, ["LineMedia:Ffmpeg"] = ffmpeg,
            ["GpuScheduling:Enabled"] = "true", ["GpuScheduling:ReviewPipe"] = pipe,
            ["GpuScheduling:ComfyPort"] = "8188",
            ["LineChatGateway:Enabled"] = "true", ["LineChatGateway:RagEnabled"] = "false",
            ["HighLevelLlm:Enabled"] = "true", ["HighLevelLlm:Provider"] = "ollama",
            ["HighLevelLlm:BaseUrl"] = Ollama, ["HighLevelLlm:DefaultModel"] = Model,
            ["HighLevelLlm:ApiKey"] = "", ["HighLevelLlm:TimeoutSeconds"] = "120",
            ["HighLevelLlm:AllowModelOverride"] = "false", ["LlmProxy:AllowModelOverride"] = "false",
            ["LlmProxy:Enabled"] = "true", ["LlmProxy:Provider"] = "ollama",
            ["LlmProxy:BaseUrl"] = Ollama, ["LlmProxy:DefaultModel"] = Model,
            ["LlmProxy:ApiKey"] = "", ["LlmProxy:UnixSocketPath"] = ""
        });

    private sealed record Job(Guid Prompt, string Tag, string TaskId);

    private sealed class LiveDispatcher(MediaService media, LineGpuConcurrencyTests test, CancellationToken ct)
        : IExecutionDispatcher
    {
        public volatile Job? Submitted;
        public volatile JsonObject? Terminal;
        public volatile bool Reviewing;
        public int Proposals;
        private string? lastState;

        public async Task<ExecutionResult> DispatchAsync(ApprovedRequest request)
        {
            var capability = request.CapabilityId;
            ICapabilityHandler handler = capability switch
            {
                "media.propose" => new MediaProposalHandler(),
                "media.generate" or "media.status" => new MediaHandler(capability, media),
                _ => throw new InvalidOperationException("Unexpected live capability.")
            };
            var (success, payload, error) = await handler.ExecuteAsync(request.RequestId, request.Route,
                request.Payload, request.Scope, ct);
            if (!success)
            {
                test.Report(capability, "worker_failed");
                return ExecutionResult.Fail(request.RequestId, error!);
            }
            if (capability == "media.propose")
            {
                Interlocked.Increment(ref Proposals);
                test.Report(capability, "proposed");
                return ExecutionResult.Ok(request.RequestId, payload!);
            }
            var data = JsonNode.Parse(payload!)!.AsObject();
            if (capability == "media.generate")
            {
                var parts = data["job_id"]!.GetValue<string>().Split('.');
                Submitted = new(Guid.ParseExact(parts[0], "N"), Guid.ParseExact(parts[1], "N").ToString("N"), request.TaskId);
                test.Report(capability, "queued", new { prompt_id = Submitted.Prompt });
            }
            else
            {
                var state = (data["phase"] ?? data["error"] ?? data["status"])!.GetValue<string>();
                if (state != lastState) test.Report(capability, state, new { generation_ms = data["generation_ms"] });
                lastState = state;
                if (state == "reviewing") Reviewing = true;
                if (data["status"]?.ToString() is not ("queued" or "running")) Terminal = data;
            }
            return ExecutionResult.Ok(request.RequestId, payload!);
        }
    }

    // Observe the real named client inside the broker's scheduling pipeline. Never supply a response.
    private sealed class ReviewObserver(ChatObserver observer) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            if (request.RequestUri!.AbsolutePath != "/api/chat") return response;
            try
            {
                await response.Content.LoadIntoBufferAsync(4 * 1024 * 1024, ct);
                var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
                var slots = JsonNode.Parse(body!["message"]!["content"]!.ToString())!.AsObject();
                observer.TraceReview(slots.Select(kv => kv.Key).SequenceEqual(["subject", "scene", "action"]),
                    slots.All(kv => MediaObservation.ValidPhrase(kv.Value?.ToString() ?? "")));
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or NullReferenceException)
            {
                observer.TraceReview(false, false);
            }
            return response;
        }
    }

    private sealed class ChatObserver(LineGpuConcurrencyTests test) : DelegatingHandler
    {
        public void TraceReview(bool ordered, bool phrases) =>
            test.Report("ollama.review", "measured", new { ordered, phrases });
        public volatile bool InFlight;
        public volatile bool Completed;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct));
            if (request.RequestUri != new Uri(Ollama + "/api/chat") || body?["model"]?.ToString() != Model ||
                body["options"]?["num_gpu"]?.GetValue<int>() != 0 ||
                body["think"]?.GetValue<bool>() != false || body["stream"]?.GetValue<bool>() != false)
                throw new InvalidOperationException("Unexpected LINE model request.");
            var start = test.clock.ElapsedMilliseconds;
            test.Report("ollama.chat", "started", new { model = Model, think = false, num_gpu = 0 });
            InFlight = true;
            HttpResponseMessage? response = null;
            try
            {
                response = await base.SendAsync(request, ct);
                await response.Content.LoadIntoBufferAsync(16 * 1024 * 1024, ct);
                var json = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
                Completed = response.IsSuccessStatusCode && json != null &&
                    string.Equals(json["model"]?.ToString(), Model, StringComparison.OrdinalIgnoreCase) &&
                    json["done"]?.GetValue<bool>() == true && json["done_reason"]?.ToString() != "length" &&
                    json["eval_count"]?.GetValue<int>() > 0 &&
                    !string.IsNullOrWhiteSpace(json["message"]?["content"]?.ToString());
                return response;
            }
            catch { response?.Dispose(); throw; }
            finally
            {
                InFlight = false;
                test.Report("ollama.chat", Completed ? "completed" : "inference_failed",
                    new { duration_ms = test.clock.ElapsedMilliseconds - start });
            }
        }
    }

    private static HttpClient Local(string url) => new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false
    }) { BaseAddress = new Uri(url), Timeout = TimeSpan.FromSeconds(30) };

    [LiveFact]
    public async Task SignedLineHelpAndCpuQwenAnswerDuringComfyVideoThenReview()
    {
        var root = Environment.GetEnvironmentVariable("B4A_GPU_OUTPUT") ?? "";
        var ffmpeg = Environment.GetEnvironmentVariable("B4A_MEDIA_FFMPEG") ?? "";
        Assert.True(Path.IsPathFullyQualified(root) && Directory.Exists(root), "Set B4A_GPU_OUTPUT to ComfyUI's output root.");
        Assert.True(Path.IsPathFullyQualified(ffmpeg) && File.Exists(ffmpeg), "Set B4A_MEDIA_FFMPEG to ffmpeg.");
        var probe = Path.Combine(Path.GetDirectoryName(ffmpeg)!, "ffprobe" + Path.GetExtension(ffmpeg));
        Assert.True(File.Exists(probe), "ffprobe must be beside ffmpeg.");

        var pipeName = "b4a-gpu-live-" + Guid.NewGuid().ToString("N");
        using var comfy = Local("http://127.0.0.1:8188");
        using var ollama = Local(Ollama);
        using var review = MediaService.CreateReviewPipeClient(pipeName);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(22));
        var ct = deadline.Token;
        var service = new MediaService(comfy, review, ffmpegPath: ffmpeg, stopping: ct);
        var worker = new LiveDispatcher(service, this, ct);
        var observer = new ChatObserver(this);
        var host = new LiveHost(worker, observer, root, ffmpeg, pipeName);
        try
        {
            Report("test", "started");
            await host.InitializeAsync();
            host.Client.Timeout = TimeSpan.FromSeconds(120);
            var options = host.Services.GetRequiredService<BrokerArtifactDownloadOptions>();
            options.SigningSecret = Guid.NewGuid().ToString("N");
            var access = host.Services.GetRequiredService<HighLevelCoordinatorOptions>().AccessRoot;
            Directory.CreateDirectory(access);
            options.SidecarLastTunnelUrlPath = Path.Combine(access, "gpu-live-endpoint.txt");
            await File.WriteAllTextAsync(options.SidecarLastTunnelUrlPath, "https://media.test/webhook/line/", ct);

            var coordinator = host.Services.GetRequiredService<HighLevelCoordinator>();
            await CheckGpu(host, ollama, "gpu.before", ct);
            await StartVideo(host, coordinator, worker, ct);
            var delivery = WaitForRelease(host, coordinator, worker, ollama, root, probe, ct);
            // Keep polling and probing the actual job even when a concurrent LINE assertion fails.
            await Task.WhenAll(delivery, CheckOverlap(host, worker, observer, comfy, ollama, delivery, ct));
        }
        catch (Exception ex)
        {
            Report("test", "failed", new { error = ex.GetType().Name });
            throw;
        }
        finally
        {
            await deadline.CancelAsync();
            try { await host.DisposeAsync(); }
            finally
            {
                if (worker.Submitted is { } job && Source(root, job, worker.Terminal) is { } file)
                {
                    File.Delete(file);
                    Report("cleanup", "removed");
                }
            }
        }
        Report("test", "passed");
    }

    private async Task<JsonNode> Send(LiveHost host, string stage, string message)
    {
        var start = clock.ElapsedMilliseconds;
        Report(stage, "started");
        var response = await host.SendLineWorkerSignedAsync(HttpMethod.Post, "/api/v1/high-level/line/process",
            JsonSerializer.Serialize(new { user_id = lineId, message, event_ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }));
        var data = JsonNode.Parse(response.Body)?["data"];
        var ok = response.SuccessFlag == true && data != null && data["error"] == null;
        Report(stage, ok ? "ok" : "failed", new { http = response.Status, duration_ms = clock.ElapsedMilliseconds - start });
        Assert.True(ok, $"{stage}: signed LINE request failed.");
        Assert.Equal(user, data!["effective_user_id"]?.ToString());
        return data;
    }

    private async Task<string> Preview(LiveHost host, string stage, string message, string expected)
    {
        var preview = await Send(host, stage, message);
        Assert.Contains("尚未派工", preview["reply"]!.ToString());
        Assert.Contains(expected, preview["reply"]!.ToString());
        return $"/工作包 {preview["work_package_token"]!.GetValue<string>()} confirm";
    }

    private async Task StartVideo(LiveHost host, HighLevelCoordinator coordinator, LiveDispatcher worker, CancellationToken ct)
    {
        using var reg = await host.Client.PostAsJsonAsync("/api/v1/portal/auth/register",
            new { user_id = user, password = Guid.NewGuid().ToString("N"), display_name = "Test" }, ct);
        reg.EnsureSuccessStatusCode();
        var code = (await reg.Content.ReadFromJsonAsync<JsonObject>(ct))!["data"]!["line_verification"]!["code"]!.GetValue<string>();
        await Send(host, "line.verify", $"/verify {user} {code}");
        var confirm = await Preview(host, "video.preview", "/影片 10 " + Brief, "短片提案（10 秒）：" + Brief);
        Assert.Equal(0, worker.Proposals);
        Assert.Contains("核對", (await Send(host, "video.confirm", confirm))["reply"]!.ToString());
        Assert.Equal(1, worker.Proposals);
        var card = Assert.Single(coordinator.ListPendingLineNotifications(), n => n.UserId == lineId);
        Assert.Equal("media_proposal_video", card.MediaType);
        Assert.Contains("片長：10 秒", card.Title);
        coordinator.CompleteLineNotification(card.NotificationId, "sent");
        Assert.Null(worker.Submitted);
        var dispatch = await Send(host, "proposal.confirm", $"/媒體提案 {card.Body} confirm");
        Assert.Contains("已確認", dispatch["reply"]!.ToString());
    }

    private static async Task<bool> Running(HttpClient comfy, Job job, CancellationToken ct)
    {
        var queue = await comfy.GetFromJsonAsync<JsonObject>("queue", ct);
        return queue?["queue_running"] is JsonArray running && running.OfType<JsonArray>().Any(entry =>
            entry.Count > 2 && entry[1]?.ToString() == job.Prompt.ToString() &&
            entry[2]?["10"]?["inputs"]?["filename_prefix"]?.ToString() == "b4a/" + job.Tag);
    }

    private async Task CheckOverlap(LiveHost host, LiveDispatcher worker, ChatObserver observer, HttpClient comfy,
        HttpClient ollama, Task delivery, CancellationToken ct)
    {
        while (worker.Submitted is not { } job || !await Running(comfy, job, ct))
        {
            Assert.False(delivery.IsCompleted || worker.Reviewing || worker.Terminal != null,
                "Did not observe the submitted prompt in ComfyUI queue_running.");
            await Task.Delay(500, ct);
        }
        Report("comfy.queue", "running");
        var start = clock.ElapsedMilliseconds;
        var help = await Send(host, "line.help", "?help");
        Assert.Equal("matched help query", help["decision_reason"]?.ToString());
        Assert.False(string.IsNullOrWhiteSpace(help["reply"]?.ToString()));
        Assert.True(clock.ElapsedMilliseconds - start < 5000, "Immediate LINE command took at least five seconds.");

        await ThroughWorker(host, help["reply"]!.ToString(), ct);
        var confirm = await Preview(host, "line.question", Question, "一般問答");
        var answer = Send(host, "line.question.confirm", confirm);
        await Task.WhenAll(answer, ObserveCpu(answer, observer, ollama, ct), HelpDuringInference());
        var reply = await answer;
        Assert.True(observer.Completed, "No completed local Qwen4 inference for signed LINE question.");
        Assert.Equal("conversation", reply["mode"]?.ToString());
        Assert.Equal(2, reply["history_count"]!.GetValue<int>());
        Assert.Contains("巴黎", reply["reply"]!.ToString());
        var history = host.Services.GetRequiredService<LineChatGateway>().GetConversation(user);
        Assert.Equal(Question, history[0].Content);
        Assert.Equal(reply["reply"]!.ToString(), history[1].Content);
        Assert.True(await Running(comfy, worker.Submitted!, ct), "ComfyUI finished before both LINE replies.");
        Report("comfy.queue", "overlap_verified", new { duration_ms = clock.ElapsedMilliseconds - start });

        async Task HelpDuringInference()
        {
            while (!observer.InFlight && !answer.IsCompleted) await Task.Delay(50, ct);
            Assert.True(observer.InFlight);
            var then = clock.ElapsedMilliseconds;
            var reply = await Send(host, "line.help.concurrent", "?help");
            Assert.Equal("matched help query", reply["decision_reason"]?.ToString());
            Assert.True(observer.InFlight && clock.ElapsedMilliseconds - then < 5000);
        }
    }

    sealed class PushCapture : HttpMessageHandler
    {
        public readonly TaskCompletionSource<JsonNode> Pushed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("/v2/bot/message/push", request.RequestUri!.AbsolutePath);
            Pushed.TrySetResult(JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }

    private async Task ThroughWorker(LiveHost host, string expected, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(TimeSpan.FromSeconds(5));
        var capture = new PushCapture();
        using var line = new LineApiClient("test", "test", capture);
        var root = host.Services.GetRequiredService<HighLevelCoordinatorOptions>().AccessRoot;
        using var receiver = new WebhookReceiver(8081, "127.0.0.1", line, root, "http://localhost", NullLogger.Instance);
        using var handler = host.Factory.Server.CreateHandler();
        var dispatcher = new InboundDispatcher(receiver, line, lineId, "http://localhost", NullLogger.Instance,
            notificationPollInterval: TimeSpan.MaxValue, workerKeyId: BrokerAuthorizationFixture.LineWorkerKeyId,
            workerSharedSecret: BrokerAuthorizationFixture.LineWorkerSecret, brokerHandler: handler);
        var start = clock.ElapsedMilliseconds;
        receiver.InboundQueue.Enqueue(new InboundMessage { MessageId = Guid.NewGuid().ToString("N"), UserId = lineId,
            Type = InboundMessageType.Text, Text = "?help", IsDirect = true, Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
        var run = dispatcher.RunAsync(stop.Token);
        try
        {
            var sent = await capture.Pushed.Task.WaitAsync(stop.Token);
            Assert.Equal(lineId, sent["to"]?.ToString());
            Assert.Equal(expected, sent["messages"]?[0]?["text"]?.ToString());
            Report("line.worker.help", "ok", new { duration_ms = clock.ElapsedMilliseconds - start });
        }
        finally
        {
            await stop.CancelAsync();
            await run;
        }
    }

    private async Task ObserveCpu(Task answer, ChatObserver observer, HttpClient ollama, CancellationToken ct)
    {
        var cpuObserved = false;
        while (!answer.IsCompleted)
        {
            if (observer.InFlight)
            {
                var ps = await ollama.GetFromJsonAsync<JsonObject>("api/ps", ct);
                var resident = ps!["models"]!.AsArray().OfType<JsonObject>().SingleOrDefault(m =>
                    string.Equals(m["name"]?.ToString(), Model, StringComparison.OrdinalIgnoreCase));
                if (resident != null && observer.InFlight)
                {
                    var bytes = resident["size_vram"]!.GetValue<long>();
                    if (!cpuObserved || bytes != 0)
                        Report("ollama.ps", "resident", new { model = Model, size_vram = bytes });
                    Assert.Equal(0L, bytes);
                    cpuObserved = true;
                }
            }
            await Task.WhenAny(answer, Task.Delay(200, ct));
            ct.ThrowIfCancellationRequested();
        }
        Assert.True(cpuObserved, "Missing /api/ps evidence during Qwen4 inference.");
    }

    private async Task CheckGpu(LiveHost host, HttpClient ollama, string stage, CancellationToken ct)
    {
        var start = clock.ElapsedMilliseconds;
        using var client = host.Services.GetRequiredService<IHttpClientFactory>().CreateClient("local-rag");
        using var warm = await client.PostAsJsonAsync(Ollama + "/api/generate", new { model = Model }, ct);
        warm.EnsureSuccessStatusCode();
        var ps = await ollama.GetFromJsonAsync<JsonObject>("api/ps", ct);
        var bytes = ps!["models"]!.AsArray().Single(m =>
            string.Equals(m?["name"]?.ToString(), Model, StringComparison.OrdinalIgnoreCase))!["size_vram"]!.GetValue<long>();
        Report(stage, "resident", new { size_vram = bytes, duration_ms = clock.ElapsedMilliseconds - start });
        Assert.True(bytes > 0, "Expected GPU placement outside media lease.");
    }

    private async Task WaitForRelease(LiveHost host, HighLevelCoordinator coordinator, LiveDispatcher worker, HttpClient ollama,
        string root, string probe, CancellationToken ct)
    {
        HighLevelLineNotification? notice;
        while ((notice = coordinator.ListPendingLineNotifications().SingleOrDefault(n => n.UserId == lineId &&
            (n.MediaType == "video" || n.Title == "媒體未交付"))) == null)
            await Task.Delay(500, ct);

        var job = worker.Submitted;
        var status = worker.Terminal;
        var audit = job == null ? null : host.Services.GetRequiredService<IAuditService>()
            .QueryEvents("SEMANTIC_RELEASE_CHECK", taskId: job.TaskId).SingleOrDefault();
        var report = audit == null ? null : JsonNode.Parse(audit.Details);
        var code = report?["code"]?.ToString();
        int? Percent(string field) => report?["media"]?["fields"]?.AsArray()
            .SingleOrDefault(f => f?["name"]?.ToString() == field)?["percent"]?.GetValue<int>();
        var result = status?["error"]?.ToString() == "review_failed" ? "review_inference_failed"
            : status?["status"]?.ToString() != "completed" ? "generation_failed"
            : code == null ? "release_check_failed"
            : code != "matched" ? "review_rejected"
            : notice.MediaType != "video" ? "delivery_failed" : "released";
        Report("release", result, new { code, frames = status?["review"]?["frame_count"],
            subject_pct = Percent("subject"), scene_pct = Percent("scene"), action_pct = Percent("action"),
            threshold = report?["media"]?["threshold"],
            generation_ms = status?["generation_ms"], published = notice.ContentUrl != null });

        Assert.NotNull(job);
        if (result != "released")
            Assert.True(notice.ContentUrl == null && notice.PreviewUrl == null, "Rejected media must not have delivery links.");
        if (Source(root, job, status) is { } file)
            await Probe(probe, file, ct);
        else
            Assert.Fail($"Missing ComfyUI output: {result}.");
        await CheckGpu(host, ollama, "gpu.after", ct);
        Assert.True(worker.Reviewing, "Missing media.status reviewing phase.");
        Assert.Equal(Model, status!["review"]!["model"]?.ToString());
        Assert.Equal(3, status["review"]!["frame_count"]!.GetValue<int>());
        Assert.True(status["generation_ms"]!.GetValue<long>() > 0);
        Assert.Equal(80, report!["media"]!["threshold"]!.GetValue<int>());
        var fields = report["media"]!["fields"]!.AsArray();
        Assert.Equal(new[] { "subject", "scene", "action" }, fields.Select(f => f!["name"]!.ToString()));
        var conflict = fields.Any(f => f!["conflict"]!.GetValue<bool>());
        var shortfall = fields.Any(f => f!["percent"]!.GetValue<int>() < 80);
        if (conflict || shortfall)
        {
            // A real generative workload is not a deterministic delivery fixture.
            Assert.Equal(conflict ? "content_conflict" : "similarity_below_threshold", code);
            Assert.Equal("review_rejected", result);
            Assert.Equal("媒體未交付", notice.Title);
            Assert.Null(notice.ContentUrl);
            Assert.Null(notice.PreviewUrl);
            return;
        }
        Assert.Equal("matched", code);
        Assert.Equal("released", result);
        Assert.NotNull(notice.ContentUrl);
        Assert.NotNull(notice.PreviewUrl);
        Assert.Contains("片長：10 秒", notice.Body);
        Assert.Contains("解析度：384 × 256", notice.Body);
    }

    // review_failed intentionally omits the artifact path. Match only this submission's random tag.
    private static string? Source(string root, Job job, JsonObject? status)
    {
        var dir = new DirectoryInfo(Path.Combine(root, "b4a"));
        if (!dir.Exists) return null;
        Assert.False(dir.Attributes.HasFlag(FileAttributes.ReparsePoint));
        var artifact = status?["artifact"]?.ToString();
        var file = dir.EnumerateFiles(job.Tag + "_*_.webm").SingleOrDefault(f =>
            (artifact == null || artifact == "b4a/" + f.Name) &&
            Regex.IsMatch(f.Name, @"\A" + job.Tag + @"_[0-9]+_\.webm\z"));
        if (file == null) return null;
        Assert.False(file.Attributes.HasFlag(FileAttributes.ReparsePoint));
        return file.FullName;
    }

    private async Task Probe(string probe, string file, CancellationToken ct)
    {
        var info = new ProcessStartInfo(probe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            ArgumentList = { "-v", "error", "-select_streams", "v:0", "-show_entries",
                "stream=width,height,nb_read_frames:format=duration", "-count_frames", "-of", "json", file }
        };
        using var process = Process.Start(info)!;
        string json;
        try
        {
            json = await process.StandardOutput.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
        }
        finally { if (!process.HasExited) process.Kill(true); }
        Assert.Equal(0, process.ExitCode);
        var metadata = JsonNode.Parse(json)!;
        var stream = metadata["streams"]![0]!;
        var width = stream["width"]!.GetValue<int>();
        var height = stream["height"]!.GetValue<int>();
        var seconds = decimal.Parse(metadata["format"]!["duration"]!.ToString(), CultureInfo.InvariantCulture);
        var frames = int.Parse(stream["nb_read_frames"]!.ToString(), CultureInfo.InvariantCulture);
        Report("ffprobe", "measured", new { width, height, seconds, frames });
        Assert.Equal(240, frames);
        Assert.Equal((384, 256), (width, height));
        Assert.InRange(seconds, 9.999m, 10.001m);
    }
}
