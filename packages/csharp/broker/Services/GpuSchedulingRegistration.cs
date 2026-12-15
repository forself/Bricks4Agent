using BrokerCore.Services;

namespace Broker.Services;

internal static class GpuSchedulingRegistration
{
    public static void AddGpuScheduling(this IServiceCollection services, IConfiguration config, LlmProxyOptions proxy)
    {
        var comfyPort = config.GetValue("GpuScheduling:ComfyPort", 8188);
        var high = config.GetSection("HighLevelLlm").Get<HighLevelLlmOptions>() ?? new();
        var local = new Uri(proxy.BaseUrl);
        var highUri = new Uri(high.BaseUrl);
        static bool Loopback(Uri uri) => uri is { Host: "localhost" or "127.0.0.1", Scheme: "http",
            PathAndQuery: "/", UserInfo: "", Fragment: "" };
        if (!Loopback(local) || !Loopback(highUri) || highUri.Port != local.Port ||
            high.Provider != "ollama" || proxy.Provider != "ollama" || proxy.DefaultModel != LlmProxyOptions.DefaultOllamaModel ||
            high.DefaultModel != proxy.DefaultModel || high.AllowModelOverride || proxy.AllowModelOverride ||
            !string.IsNullOrWhiteSpace(high.ApiKey) || !string.IsNullOrWhiteSpace(proxy.ApiKey) ||
            comfyPort is < 1 or > 65535 || comfyPort == local.Port)
            throw new InvalidOperationException("GPU scheduling requires one pinned local Qwen4 provider and a dedicated ComfyUI port.");

        var ollama = new Uri($"http://127.0.0.1:{local.Port}/");
        services.AddHttpClient("gpu-ollama-control", client =>
        {
            client.BaseAddress = ollama;
            client.Timeout = TimeSpan.FromSeconds(60);
        }).ConfigurePrimaryHttpMessageHandler(LocalHandler);
        services.AddHttpClient("gpu-comfy-control", client =>
        {
            client.BaseAddress = new Uri($"http://127.0.0.1:{comfyPort}/");
            client.Timeout = TimeSpan.FromSeconds(10);
            client.MaxResponseContentBufferSize = 4 * 1024 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(LocalHandler);
        services.AddSingleton(sp =>
        {
            var clients = sp.GetRequiredService<IHttpClientFactory>();
            return new GpuScheduler(clients.CreateClient("gpu-ollama-control"), clients.CreateClient("gpu-comfy-control"),
                sp.GetRequiredService<ILogger<GpuScheduler>>(), sp.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);
        });
        services.AddHostedService(sp => sp.GetRequiredService<GpuScheduler>());
        services.AddHttpClient("local-rag").ScheduleLocalInference(true);
        services.AddHttpClient("local-embedding").ScheduleLocalInference(true);
        services.AddHttpClient("qwen4-review", client =>
        {
            client.BaseAddress = ollama;
            client.Timeout = TimeSpan.FromMinutes(5);
            client.MaxResponseContentBufferSize = 4 * 1024 * 1024;
        }).ScheduleLocalInference(true);
        services.AddHostedService<MediaReviewPipe>();
    }

    static HttpClientHandler LocalHandler() => new() { AllowAutoRedirect = false, UseProxy = false, UseCookies = false };

    public static IHttpClientBuilder ScheduleLocalInference(this IHttpClientBuilder builder, bool enabled) =>
        enabled ? builder.ConfigurePrimaryHttpMessageHandler(LocalHandler)
            .AddHttpMessageHandler(sp => new ScheduledInferenceHandler(sp.GetRequiredService<GpuScheduler>())) : builder;
}
