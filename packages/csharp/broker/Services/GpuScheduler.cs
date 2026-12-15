using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using BrokerCore.Contracts;
using BrokerCore.Services;

namespace Broker.Services;

// One local Ollama service and one dedicated ComfyUI queue per Broker.
// Submission is short-lived; the Comfy queue, not the submission RPC, owns the GPU afterwards.
public sealed class GpuScheduler(HttpClient ollama, HttpClient comfy, ILogger<GpuScheduler> log,
    CancellationToken shutdown = default) : BackgroundService
{
    const string Model = LlmProxyOptions.DefaultOllamaModel;
    const long MinimumFree = 20L * 1024 * 1024 * 1024;
    readonly SemaphoreSlim gate = new(1, 1);
    readonly SemaphoreSlim submissions = new(1, 1);
    volatile bool media;
    bool recovered;
    bool releasing;

    public async Task<ExecutionResult> GenerateAsync(ApprovedRequest request, IExecutionDispatcher inner)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        wait.CancelAfter(TimeSpan.FromMinutes(20));
        var ct = wait.Token;
        try
        {
            await submissions.WaitAsync(ct);
            try
            {
                while (true)
                {
                    await gate.WaitAsync(ct);
                    try
                    {
                        if (!media && !await BusyAsync(ct))
                        {
                            await DrainAsync(gpu: true, ct);
                            if (!await EnoughFreeAsync(ct))
                                return ExecutionResult.Fail(request.RequestId, "Not enough free GPU memory for media generation.");
                            media = recovered = true;
                            log.LogInformation("GPU lease acquired: ComfyUI for {RequestId}; Qwen4 restricted to CPU", request.RequestId);
                            // No retries here: even an RPC error might mean Comfy accepted the job.
                            return await inner.DispatchAsync(request);
                        }
                        media = true;
                    }
                    finally { gate.Release(); }
                    await Task.Delay(1000, ct);
                }
            }
            finally { submissions.Release(); }
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidDataException or OperationCanceledException)
        {
            log.LogWarning("GPU scheduling failed for {RequestId}: {Type}", request.RequestId, e.GetType().Name);
            return ExecutionResult.Fail(request.RequestId, "Local GPU scheduling unavailable.");
        }
    }

    internal async Task<HttpResponseMessage> InferAsync(HttpRequestMessage request,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        if (uri.Host is not ("127.0.0.1" or "localhost") || uri.Scheme != "http" ||
            uri.Port != ollama.BaseAddress!.Port || uri.UserInfo.Length != 0 || uri.Query.Length != 0)
            throw new InvalidOperationException("Only the shared local Ollama service is allowed.");
        request.RequestUri = new UriBuilder(uri) { Host = ollama.BaseAddress.Host }.Uri;
        if (request.Method == HttpMethod.Get && uri.AbsolutePath == "/api/tags" ||
            request.Method == HttpMethod.Post && uri.AbsolutePath == "/api/show")
            return await send(request, ct);
        if (request.Method != HttpMethod.Post ||
            uri.AbsolutePath is not ("/api/chat" or "/api/generate" or "/api/embed" or "/api/embeddings"))
            throw new InvalidOperationException("Unsupported local inference route.");
        var original = request.Content ?? throw new InvalidDataException();
        var body = await original.ReadFromJsonAsync<JsonObject>(ct) ?? throw new InvalidDataException();
        var embedding = uri.AbsolutePath is "/api/embed" or "/api/embeddings";
        if (!embedding && body["model"]?.ToString() != Model)
            throw new InvalidOperationException("Local inference model is pinned.");

        await gate.WaitAsync(ct);
        try
        {
            if (!recovered)
            {
                // A Broker restart must not allow a new inference to race an unfinished clip.
                try { media = await BusyAsync(ct); }
                catch (Exception e) when (!ct.IsCancellationRequested &&
                    e is HttpRequestException or InvalidDataException or JsonException or OperationCanceledException)
                {
                    media = true;
                    log.LogWarning("Cannot verify ComfyUI queue: {Type}; restricting inference to CPU", e.GetType().Name);
                }
                if (media) await DrainAsync(gpu: true, ct);
                recovered = true;
            }
            bool cpu = media || embedding;
            var options = body["options"] as JsonObject;
            if (options == null) body["options"] = options = new JsonObject();
            if (cpu) options["num_gpu"] = 0;
            else options.Remove("num_gpu");
            body["stream"] = false;
            body["keep_alive"] = "5m";
            if (!embedding) body["think"] = false;
            original.Dispose();
            request.Content = JsonContent.Create(body);
            log.LogInformation("Shared inference {Route} {Device}; media lease={Active}", uri.AbsolutePath, cpu ? "CPU" : "GPU", media);
            var result = await send(request, ct);
            try
            {
                // DelegatingHandler normally returns after headers; hold the lease until the final bytes.
                await result.Content.LoadIntoBufferAsync(16 * 1024 * 1024, ct);
                return result;
            }
            catch { result.Dispose(); throw; }
        }
        finally { gate.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (!media) continue;
            try { await CheckReleaseAsync(stoppingToken); }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning("GPU release pending: {Type}; keeping inference on CPU", e.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
            }
        }
    }

    internal async Task CheckReleaseAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (!media) return;
            if (await BusyAsync(ct))
            {
                releasing = false;
                return;
            }
            if (!releasing)
            {
                using var freed = await comfy.PostAsJsonAsync("free", new { unload_models = true, free_memory = true }, ct);
                freed.EnsureSuccessStatusCode();
                releasing = true;
                return; // ComfyUI processes /free asynchronously.
            }
            if (!await EnoughFreeAsync(ct)) return;
            await DrainAsync(gpu: false, ct);
            media = releasing = false;
            log.LogInformation("GPU lease released: ComfyUI idle; Qwen4 eligible for GPU");
        }
        finally { gate.Release(); }
    }

    async Task<bool> BusyAsync(CancellationToken ct)
    {
        var q = await comfy.GetFromJsonAsync<JsonObject>("queue", ct);
        if (q?["queue_pending"] is not JsonArray pending || q["queue_running"] is not JsonArray running)
            throw new InvalidDataException("Invalid ComfyUI queue.");
        return pending.Count != 0 || running.Count != 0;
    }

    async Task<bool> EnoughFreeAsync(CancellationToken ct)
    {
        var stats = await comfy.GetFromJsonAsync<JsonObject>("system_stats", ct);
        return stats?["devices"] is JsonArray devices &&
            devices.Any(d => d?["type"]?.ToString() == "cuda" && d["index"]?.GetValue<int>() == 0 &&
                d["vram_free"]?.GetValue<long>() >= MinimumFree);
    }

    async Task DrainAsync(bool gpu, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        var requested = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            var state = await ollama.GetFromJsonAsync<JsonObject>("api/ps", token);
            if (state?["models"] is not JsonArray models) throw new InvalidDataException("Invalid Ollama residency.");
            var pending = false;
            foreach (var item in models)
            {
                var name = item?["name"]?.GetValue<string>() ?? throw new InvalidDataException();
                if (!name.Equals(Model, StringComparison.OrdinalIgnoreCase)) continue;
                var bytes = item!["size_vram"]?.GetValue<long>() ?? throw new InvalidDataException();
                if ((bytes > 0) != gpu) continue;
                pending = true;
                if (!requested.Add(name)) continue;
                using var unload = await ollama.PostAsJsonAsync("api/generate", new { model = name, keep_alive = 0, stream = false }, token);
                unload.EnsureSuccessStatusCode();
            }
            if (!pending) return;
            await Task.Delay(250, token);
        }
    }
}

internal sealed class ScheduledInferenceHandler(GpuScheduler scheduler) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
        scheduler.InferAsync(request, base.SendAsync, ct);
}

internal sealed class ScheduledMediaDispatcher(IExecutionDispatcher inner, GpuScheduler scheduler) : IExecutionDispatcher
{
    public Task<ExecutionResult> DispatchAsync(ApprovedRequest request) =>
        request.CapabilityId == "media.generate" ? scheduler.GenerateAsync(request, inner) : inner.DispatchAsync(request);
}
