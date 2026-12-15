using BrokerCore.Services;

namespace Broker.Services;

public class HighLevelLlmOptions
{
    public bool Enabled { get; set; } = true;
    public string Provider { get; set; } = "ollama";
    public string BaseUrl { get; set; } = "http://localhost:11434";
    public string ApiKey { get; set; } = string.Empty;
    public string ApiFormat { get; set; } = "chat";
    public string DefaultModel { get; set; } = LlmProxyOptions.DefaultOllamaModel;
    public bool AllowModelOverride { get; set; }
    public bool SupportsToolCalling { get; set; }
    public bool StreamingEnabled { get; set; }
    public int TimeoutSeconds { get; set; } = 120;
    public int MaxOutputTokens { get; set; } = 256;
}
