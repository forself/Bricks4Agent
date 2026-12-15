using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BrokerCore.Services;

public partial class LlmProxyService
{
    internal const int IsolatedMaxTokens = 4096;
    internal const int IsolatedMaxResponseBytes = 1024 * 1024;
    private static readonly JsonDocumentOptions StrictJson = new() { AllowDuplicateProperties = false };

    public static LlmProxyService CreateIsolated(LlmProxyOptions options) =>
        new(options, new UnixDomainSocketEndPoint(LlmProxyOptions.IsolatedSocket));

    // The public factory pins the endpoint. Tests use a private temporary Unix socket.
    internal LlmProxyService(LlmProxyOptions options, UnixDomainSocketEndPoint endpoint)
    {
        _options = options.Snapshot();
        _options.ValidateTransport();
        if (!_options.IsIsolated)
            throw new InvalidOperationException("Expected llama-isolated.");

        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
            ActivityHeadersPropagator = null,
            AutomaticDecompression = DecompressionMethods.None,
            MaxResponseHeadersLength = 16,
            ConnectCallback = async (_, ct) =>
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await socket.ConnectAsync(endpoint, ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };
        // This authority is only an HTTP Host header. No configured URL or host resolver is used.
        _httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://b4a-model.invalid/"),
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Timeout = TimeSpan.FromSeconds(Math.Clamp(_options.TimeoutSeconds, 5, 600)),
            MaxResponseContentBufferSize = IsolatedMaxResponseBytes
        };
    }

    private ResolvedRuntimeOptions ResolveIsolatedRuntime(string? raw)
    {
        // Unlike the legacy descriptor parser, never recover from an invalid override by falling back.
        var runtime = new ResolvedRuntimeOptions
        {
            DefaultModel = LlmProxyOptions.IsolatedModel,
            SupportsToolCalling = _options.SupportsToolCalling
        };
        if (string.IsNullOrWhiteSpace(raw)) return runtime;
        var descriptor = ParseObject(raw);
        foreach (var field in descriptor.EnumerateObject())
        {
            switch (field.Name.ToLowerInvariant())
            {
                case "llm" when field.Value.ValueKind != JsonValueKind.Null:
                    Fields(field.Value, "provider", "model", "default_model", "api_format", "allow_model_override",
                        "streaming_enabled", "supports_tool_calling");
                    foreach (var member in field.Value.EnumerateObject())
                        ValidateSelection(member);
                    if (field.Value.TryGetProperty("supports_tool_calling", out var tools))
                    {
                        Require(tools.ValueKind is JsonValueKind.Null or JsonValueKind.False ||
                            (_options.SupportsToolCalling && tools.ValueKind == JsonValueKind.True));
                        runtime.SupportsToolCalling &= tools.ValueKind != JsonValueKind.False;
                    }
                    runtime.Source = "task_runtime_descriptor";
                    break;
                case "capability_ids" or "capability_grants" when
                    field.Value.ValueKind == JsonValueKind.Array && field.Value.GetArrayLength() > 0:
                    runtime.Source = "task_runtime_descriptor";
                    break;
                case "requested_execution_model" when field.Value.ValueKind != JsonValueKind.Null:
                    Require(field.Value.ValueKind == JsonValueKind.Object);
                    foreach (var member in field.Value.EnumerateObject())
                        ValidateSelection(member);
                    break;
                default:
                    ValidateSelection(field);
                    break;
            }
        }
        return runtime;
    }

    private static void ValidateSelection(JsonProperty field)
    {
        var value = field.Value;
        Require(field.Name.ToLowerInvariant() switch
        {
            "provider" => value.ValueKind == JsonValueKind.String && value.ValueEquals(LlmProxyOptions.IsolatedProvider),
            "model" or "default_model" => value.ValueKind == JsonValueKind.String &&
                (value.ValueEquals(LlmProxyOptions.IsolatedModel) || value.ValueEquals("")),
            "api_format" => value.ValueKind == JsonValueKind.String && value.ValueEquals("chat"),
            "allow_model_override" or "streaming_enabled" => value.ValueKind is JsonValueKind.False or JsonValueKind.Null,
            "base_url" or "api_key" or "unix_socket_path" => false,
            _ => true
        });
    }

    private async Task<IReadOnlyList<LlmModelInfo>> ListIsolatedModelsAsync(CancellationToken ct)
    {
        using var response = await _httpClient.GetAsync("v1/models", ct);
        var root = await ReadIsolatedResponseAsync(response, ct);
        var data = Required(root, "data", JsonValueKind.Array);
        Require(data.GetArrayLength() == 1 && Text(data[0], "id") == LlmProxyOptions.IsolatedModel);
        return [new LlmModelInfo { Name = LlmProxyOptions.IsolatedModel }];
    }

    private async Task<LlmChatResult> SendIsolatedChatAsync(JsonElement body, bool supportsTools, CancellationToken ct)
    {
        Fields(body, "scoped_token", "model", "stream", "messages", "tools");
        Require(!body.TryGetProperty("model", out _) || Text(body, "model") == LlmProxyOptions.IsolatedModel);
        Require(!body.TryGetProperty("stream", out var stream) || stream.ValueKind == JsonValueKind.False);
        var maxTokens = Math.Min(_options.MaxOutputTokens, IsolatedMaxTokens);
        var request = new JsonObject
        {
            ["model"] = LlmProxyOptions.IsolatedModel,
            ["stream"] = false,
            ["max_tokens"] = maxTokens
        };
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (body.TryGetProperty("tools", out var tools))
        {
            Require(tools.ValueKind == JsonValueKind.Array && tools.GetArrayLength() <= 64);
            if (tools.GetArrayLength() != 0)
            {
                Require(supportsTools);
                foreach (var tool in tools.EnumerateArray())
                    ValidateTool(tool, names);
                request["tools"] = JsonNode.Parse(tools.GetRawText(), documentOptions: StrictJson);
            }
        }
        request["messages"] = ChatMessages(Required(body, "messages", JsonValueKind.Array), names);
        using var content = new StringContent(request.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await _httpClient.PostAsync("v1/chat/completions", content, ct);
        var root = await ReadIsolatedResponseAsync(response, ct);
        Require(!root.TryGetProperty("error", out _) &&
            (!root.TryGetProperty("model", out _) || Text(root, "model") == LlmProxyOptions.IsolatedModel));
        var choices = Required(root, "choices", JsonValueKind.Array);
        Require(choices.GetArrayLength() == 1);
        var message = Required(choices[0], "message", JsonValueKind.Object);
        Require(!choices[0].TryGetProperty("finish_reason", out _) ||
            Text(choices[0], "finish_reason") is "stop" or "tool_calls");
        Require(!message.TryGetProperty("toolCalls", out _) && !message.TryGetProperty("function_call", out _));
        Require(!message.TryGetProperty("role", out _) || Text(message, "role") == "assistant");
        var calls = ReadCalls(message, names, history: false);
        var text = AssistantText(message, calls.Count > 0);
        var tokens = 0;
        if (root.TryGetProperty("usage", out var usage))
        {
            var count = Required(usage, "completion_tokens", JsonValueKind.Number);
            Require(count.TryGetInt32(out tokens) && tokens >= 0 && tokens <= maxTokens);
        }
        return new LlmChatResult
        {
            Model = LlmProxyOptions.IsolatedModel,
            Content = text,
            ToolCalls = calls,
            EvalCount = tokens
        };
    }

    private static async Task<JsonElement> ReadIsolatedResponseAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentEncoding.Count != 0)
            throw new InvalidOperationException($"Isolated model response rejected (HTTP {(int)response.StatusCode}).");
        // GetAsync and PostAsync buffer with MaxResponseContentBufferSize, including chunked bodies.
        return ParseObject(await response.Content.ReadAsStringAsync(ct));
    }

    private static JsonElement ParseObject(string json)
    {
        try
        {
            var value = JsonElement.Parse(json, StrictJson);
            Require(value.ValueKind == JsonValueKind.Object);
            return value;
        }
        catch (JsonException)
        {
            throw InvalidProtocol();
        }
    }

    private static InvalidOperationException InvalidProtocol() =>
        new("Invalid llama-isolated protocol or model override.");

    private static void Require(bool valid)
    {
        if (!valid) throw InvalidProtocol();
    }

    private static void Fields(JsonElement obj, params ReadOnlySpan<string> allowed)
    {
        Require(obj.ValueKind == JsonValueKind.Object);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in obj.EnumerateObject())
            Require(allowed.Contains(property.Name) && seen.Add(property.Name));
    }

    private static JsonElement Required(JsonElement obj, string name, JsonValueKind kind)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var value) || value.ValueKind != kind)
            throw InvalidProtocol();
        return value;
    }

    private static string Text(JsonElement obj, string name) => Required(obj, name, JsonValueKind.String).GetString()!;
}
