using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Broker.Services;
using BrokerCore.Contracts;
using BrokerCore.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Unit.Tests.Broker;

public sealed class GpuSchedulerTests
{
    const string Model = LlmProxyOptions.DefaultOllamaModel;

    sealed class Engine : HttpMessageHandler, IExecutionDispatcher
    {
        public bool Running;
        public long Free = 23L << 30;
        public long? Resident;
        public int Submissions, Unloads, Frees;
        public bool InvalidQueue;
        public readonly List<int?> Placements = [];
        public TaskCompletionSource? Block;
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public GpuScheduler Scheduler() => new(
            new HttpClient(this, false) { BaseAddress = new Uri("http://127.0.0.1:11434/") },
            new HttpClient(this, false) { BaseAddress = new Uri("http://127.0.0.1:8188/") },
            NullLogger<GpuScheduler>.Instance);

        public HttpClient Client(GpuScheduler scheduler) => new(new ScheduledInferenceHandler(scheduler) { InnerHandler = this })
            { BaseAddress = new Uri("http://localhost:11434/") };

        public Task<ExecutionResult> DispatchAsync(ApprovedRequest request)
        {
            if (request.CapabilityId == "media.generate")
            {
                Assert.False(Running);
                Assert.False(Resident > 0);
                Running = true;
            }
            Submissions++;
            return Task.FromResult(ExecutionResult.Ok(request.RequestId, "{}"));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/queue":
                    if (InvalidQueue) return Json(new { });
                    return Json(new { queue_pending = Array.Empty<int>(), queue_running = Running ? new[] { 1 } : [] });
                case "/system_stats":
                    return Json(new { devices = new[] { new { type = "cuda", index = 0, vram_free = Free } } });
                case "/free":
                    Assert.False(Running);
                    Frees++;
                    return Json(new { });
                case "/api/ps":
                    return Json(new { models = Resident.HasValue ? new[] { new { name = Model, size_vram = Resident } } : [] });
                case "/api/generate":
                    var unload = await request.Content!.ReadFromJsonAsync<JsonObject>(ct);
                    Assert.Equal(0, unload!["keep_alive"]!.GetValue<int>());
                    Assert.Equal(Model, unload["model"]!.ToString());
                    Resident = null;
                    Unloads++;
                    return Json(new { });
                case "/api/chat":
                case "/api/embed":
                    var body = await request.Content!.ReadFromJsonAsync<JsonObject>(ct);
                    var placement = body!["options"]?["num_gpu"]?.GetValue<int>();
                    Placements.Add(placement);
                    Started.TrySetResult();
                    if (Block != null) await Block.Task.WaitAsync(ct);
                    Resident = placement == 0 ? 0 : 1L << 30;
                    return Json(new { done = true });
                default: throw new InvalidOperationException("Unexpected engine request.");
            }
        }
    }

    static ApprovedRequest Media() => new() { CapabilityId = "media.generate", RequestId = "one", Route = "media_generate" };

    [Fact]
    public async Task AsyncSubmissionKeepsLeaseUntilQueueAndMemoryAreBothClear()
    {
        using var engine = new Engine { Resident = 22L << 30 };
        using var scheduler = engine.Scheduler();
        using var client = engine.Client(scheduler);
        var dispatcher = new ScheduledMediaDispatcher(engine, scheduler);
        Assert.True((await dispatcher.DispatchAsync(Media())).Success);
        Assert.Equal(1, engine.Unloads);
        await scheduler.CheckReleaseAsync(default);
        Assert.Equal(0, engine.Frees);
        using var during = await client.PostAsJsonAsync("api/chat", new { model = Model, options = new { num_gpu = 99 } });
        Assert.Equal(0, engine.Resident);
        engine.Running = false;
        engine.Free = 1L << 30;
        await scheduler.CheckReleaseAsync(default);
        await scheduler.CheckReleaseAsync(default);
        Assert.Equal(1, engine.Frees);
        using var pending = await client.PostAsJsonAsync("api/chat", new { model = Model });
        engine.Free = 23L << 30;
        await scheduler.CheckReleaseAsync(default);
        Assert.Equal(2, engine.Unloads);
        using var after = await client.PostAsJsonAsync("api/chat", new { model = Model });
        Assert.Equal(new int?[] { 0, 0, null }, engine.Placements);
        Assert.Equal(1, engine.Submissions);
    }

    [Fact]
    public async Task DispatchWaitsForActiveInferenceButOrdinaryCapabilitiesRemainAvailable()
    {
        using var engine = new Engine { Block = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var scheduler = engine.Scheduler();
        using var client = engine.Client(scheduler);
        var dispatcher = new ScheduledMediaDispatcher(engine, scheduler);
        var chat = client.PostAsJsonAsync("api/chat", new { model = Model });
        await engine.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var video = dispatcher.DispatchAsync(Media());
        Assert.False(video.IsCompleted);
        var normal = await dispatcher.DispatchAsync(new() { CapabilityId = "media.status" });
        Assert.True(normal.Success);
        Assert.False(engine.Running);
        engine.Block.SetResult();
        using var response = await chat;
        Assert.True((await video).Success);
        Assert.True(engine.Running);
    }

    [Fact]
    public async Task InsufficientMemoryOrUnknownQueueNeverDispatches()
    {
        using var engine = new Engine { Free = 1024 };
        using var scheduler = engine.Scheduler();
        Assert.False((await scheduler.GenerateAsync(Media(), engine)).Success);
        engine.InvalidQueue = true;
        Assert.False((await scheduler.GenerateAsync(Media(), engine)).Success);
        Assert.Equal(0, engine.Submissions);
    }

    [Fact]
    public async Task UnknownStartupQueueKeepsTextAvailableAndRequiresConfirmedRelease()
    {
        using var engine = new Engine { InvalidQueue = true, Resident = 22L << 30 };
        using var scheduler = engine.Scheduler();
        using var client = engine.Client(scheduler);
        using var cpu = await client.PostAsJsonAsync("api/chat", new { model = Model });
        Assert.Equal(0, engine.Resident);
        engine.InvalidQueue = false;
        await scheduler.CheckReleaseAsync(default);
        engine.Running = true;
        await scheduler.CheckReleaseAsync(default);
        engine.Running = false;
        await scheduler.CheckReleaseAsync(default);
        Assert.Equal(2, engine.Frees);
        await scheduler.CheckReleaseAsync(default);
        using var gpu = await client.PostAsJsonAsync("api/chat", new { model = Model });
        Assert.Equal(new int?[] { 0, null }, engine.Placements);
    }

    [Fact]
    public async Task RestartWithAnActiveQueueUsesCpuAndRejectsUnexpectedModelsAndHosts()
    {
        using var engine = new Engine { Running = true };
        using var scheduler = engine.Scheduler();
        using var client = engine.Client(scheduler);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.PostAsJsonAsync("api/chat", new { model = "other" }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.PostAsJsonAsync("http://other.invalid/api/chat", new { model = Model }));
        using var chat = await client.PostAsJsonAsync("api/chat", new { model = Model });
        using var embed = await client.PostAsJsonAsync("api/embed", new { model = "bge-m3" });
        Assert.Equal(new int?[] { 0, 0 }, engine.Placements);
    }
}
