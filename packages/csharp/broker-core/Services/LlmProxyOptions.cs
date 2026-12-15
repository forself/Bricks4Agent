namespace BrokerCore.Services;

public class LlmProxyOptions
{
    public const string DefaultOllamaModel = "qwen4:35b-a3b-q4_K_M";

    public bool Enabled { get; set; }
    public string Provider { get; set; } = "ollama";
    public string BaseUrl { get; set; } = "http://localhost:11434";
    public string UnixSocketPath { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
    public string ApiFormat { get; set; } = "chat";
    public string DefaultModel { get; set; } = DefaultOllamaModel;
    public bool AllowModelOverride { get; set; }
    public bool SupportsToolCalling { get; set; } = true;
    public bool StreamingEnabled { get; set; }
    public int TimeoutSeconds { get; set; } = 120;
    public int MaxOutputTokens { get; set; } = AnthropicMessagesAdapter.DefaultMaxOutputTokens;

    internal const string IsolatedProvider = "llama-isolated";
    internal const string IsolatedModel = "b4a-local";
    internal const string IsolatedSocket = "/run/b4a-model/llama.sock";

    public bool IsIsolated => string.Equals(Provider?.Trim(), IsolatedProvider, StringComparison.OrdinalIgnoreCase);

    public void ValidateTransport()
    {
        if (!IsIsolated)
        {
            if (!string.IsNullOrEmpty(UnixSocketPath))
                throw new InvalidOperationException("LlmProxy:UnixSocketPath requires provider llama-isolated.");
            return;
        }

        if (Provider != IsolatedProvider || UnixSocketPath != IsolatedSocket ||
            DefaultModel != IsolatedModel || ApiFormat != "chat" || AllowModelOverride ||
            StreamingEnabled || !string.IsNullOrEmpty(ApiKey) || MaxOutputTokens <= 0)
            throw new InvalidOperationException(
                "llama-isolated requires the fixed Unix socket, b4a-local, chat, a positive token limit, no override, streaming or API key.");
    }

    internal LlmProxyOptions Snapshot() => (LlmProxyOptions)MemberwiseClone();
}
