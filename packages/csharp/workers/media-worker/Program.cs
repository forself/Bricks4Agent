using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using WorkerSdk;

namespace MediaWorker;

internal static class MediaWorkerHost
{
    public static async Task Main(string[] args)
    {
        var config = new ConfigurationBuilder().AddEnvironmentVariables("WORKER_").AddCommandLine(args).Build();
        var auth = WorkerAuthSettings.Resolve(config.GetValue("Worker:Auth:AllowUnauthenticated", false),
            config["Worker:Auth:WorkerType"], "media-worker", config["Worker:Auth:KeyId"], config["Worker:Auth:SharedSecret"]);
        using var logs = LoggerFactory.Create(b => b.AddConsole());
        var host = new WorkerHost(new WorkerHostOptions {
            BrokerHost = config["Worker:BrokerHost"] ?? "localhost", BrokerPort = config.GetValue("Worker:BrokerPort", 7000),
            WorkerId = config["Worker:WorkerId"] ?? $"media-{Guid.NewGuid():N}"[..20], MaxConcurrent = 1,
            WorkerType = auth.WorkerType, WorkerAuthKeyId = auth.KeyId, WorkerAuthSharedSecret = auth.SharedSecret
        }, logs.CreateLogger<WorkerHost>());
        var port = config.GetValue("Media:Port", 8188);
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false }) {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/"), Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 4_194_304
        };
        using var stop = new CancellationTokenSource();
        using var review = MediaService.CreateReviewPipeClient(config["Media:Review:Pipe"]);
        var service = new MediaService(http, review,
            ffmpegPath: config["Media:Review:FfmpegPath"] ?? "ffmpeg", stopping: stop.Token);
        foreach (var capability in new[] { "media.generate", "media.status" }) host.RegisterHandler(new MediaHandler(capability, service));
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        await host.RunAsync(stop.Token);
    }
}
