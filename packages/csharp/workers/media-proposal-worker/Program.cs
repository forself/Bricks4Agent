using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using WorkerSdk;

namespace MediaProposalWorker;

public static class MediaProposalHost
{
    public static async Task Main(string[] args)
    {
        var config = new ConfigurationBuilder().AddEnvironmentVariables("WORKER_").AddCommandLine(args).Build();
        using var logs = LoggerFactory.Create(b => b.AddConsole());
        var host = Create(config, logs.CreateLogger<WorkerHost>());
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        await host.RunAsync(stop.Token);
    }

    public static WorkerHost Create(IConfiguration config, ILogger<WorkerHost> logger)
    {
        var allowUnauthenticated = config.GetValue("Worker:Auth:AllowUnauthenticated", false);
        var auth = WorkerAuthSettings.Resolve(allowUnauthenticated, config["Worker:Auth:WorkerType"],
            "media-proposal-worker", config["Worker:Auth:KeyId"], config["Worker:Auth:SharedSecret"]);
        if (!allowUnauthenticated && (string.IsNullOrWhiteSpace(auth.KeyId) || string.IsNullOrWhiteSpace(auth.SharedSecret)))
            throw new InvalidOperationException("Missing media-proposal-worker credentials. Use run-worker.ps1 -Worker media-proposal.");

        var host = new WorkerHost(new WorkerHostOptions
        {
            BrokerHost = config["Worker:BrokerHost"] ?? "localhost",
            BrokerPort = config.GetValue("Worker:BrokerPort", 7000),
            WorkerId = config["Worker:WorkerId"] ?? $"media-proposal-{Guid.NewGuid():N}"[..27],
            WorkerType = auth.WorkerType,
            WorkerAuthKeyId = auth.KeyId,
            WorkerAuthSharedSecret = auth.SharedSecret
        }, logger);
        host.RegisterHandler(new MediaProposalHandler());
        return host;
    }
}
