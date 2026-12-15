using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text.Json;
using BrokerCore.Models;
using BrokerCore.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;

namespace Unit.Tests.Core;

public class IsolatedLlmProxyTests
{
    private const string Prompt = """{"messages":[{"role":"user","content":"hello"}]}""";
    private const string Reply = """{"model":"b4a-local","choices":[{"message":{"role":"assistant","content":"ok"}}],"usage":{"completion_tokens":1}}""";

    private static LlmProxyOptions Options() => new()
    {
        Enabled = true,
        Provider = "llama-isolated",
        UnixSocketPath = "/run/b4a-model/llama.sock",
        BaseUrl = "not a URL",
        DefaultModel = "b4a-local",
        TimeoutSeconds = 5
    };

    [Fact]
    public void Configuration_FailsClosedBeforeSending()
    {
        Action<LlmProxyOptions>[] invalid =
        [
            o => o.Provider = "ollama",
            o => o.Provider = "llama-isolated ",
            o => o.UnixSocketPath = "",
            o => o.UnixSocketPath = "/run/b4a-model/other.sock",
            o => o.ApiFormat = "responses",
            o => o.DefaultModel = "other",
            o => o.AllowModelOverride = true,
            o => o.ApiKey = "secret",
            o => o.StreamingEnabled = true,
            o => o.MaxOutputTokens = -1
        ];
        foreach (var change in invalid)
        {
            var options = Options();
            change(options);
            Assert.Throws<InvalidOperationException>(options.ValidateTransport);
            Assert.Throws<InvalidOperationException>(() => LlmProxyService.CreateIsolated(options));
        }
        using var regularClient = new HttpClient();
        Assert.Throws<InvalidOperationException>(() => new LlmProxyService(regularClient, Options()));
    }

    [Fact]
    public void Runtime_CannotBeReconfiguredAfterCreation()
    {
        var options = Options();
        using var proxy = LlmProxyService.CreateIsolated(options);
        options.Provider = "anthropic";
        options.AllowModelOverride = true;
        options.DefaultModel = "other";
        var spec = proxy.BuildRuntimeSpec(new BrokerTask
        {
            RuntimeDescriptor = """
                {"llm":{"default_model":"","allow_model_override":null,"supports_tool_calling":null,"streaming_enabled":null},
                 "capability_grants":[{"capability_id":"file.read","scope":{"path":"docs"}}]}
                """
        });
        Assert.Equal("llama-isolated", spec.Provider);
        Assert.Equal("chat", spec.ApiFormat);
        Assert.Equal("b4a-local", spec.DefaultModel);
        Assert.False(spec.AllowModelOverride);
        Assert.False(spec.StreamingEnabled);
        Assert.True(spec.SupportsToolCalling);
    }

    [Theory]
    [InlineData("""{"llm":{"provider":"ollama"}}""")]
    [InlineData("""{"llm":{"model":"other"}}""")]
    [InlineData("""{"llm":{"default_model":"other"}}""")]
    [InlineData("""{"LLM":{"Default_Model":"other"}}""")]
    [InlineData("""{"llm":{"allow_model_override":true}}""")]
    [InlineData("""{"llm":{"api_format":"responses"}}""")]
    [InlineData("""{"llm":{"streaming_enabled":true}}""")]
    [InlineData("""{"llm":{"base_url":"http://example.invalid"}}""")]
    [InlineData("""{"llm":{"default_model":"other","default_model":"b4a-local"}}""")]
    [InlineData("""{"llm":{"provider":"other"},"llm":{}}""")]
    [InlineData("""{"provider":"other"}""")]
    [InlineData("""{"requested_execution_model":{"provider":"other","model":"b4a-local"}}""")]
    [InlineData("""{"requested_execution_model":{"model":"other"}}""")]
    [InlineData("""{"llm":1}""")]
    [InlineData("{")]
    public async Task RejectsTaskOverridesInBothRoutes(string descriptor)
    {
        using var proxy = Disconnected();
        var task = new BrokerTask { RuntimeDescriptor = descriptor };
        Assert.Throws<InvalidOperationException>(() => proxy.BuildRuntimeSpec(task));
        await Assert.ThrowsAsync<InvalidOperationException>(() => proxy.ChatAsync(JsonElement.Parse(Prompt), task));
    }

    [Theory]
    [InlineData("""{"model":"other"}""")]
    [InlineData("""{"provider":"ollama"}""")]
    [InlineData("""{"api_format":"responses"}""")]
    [InlineData("""{"n_predict":-1}""")]
    [InlineData("""{"max_tokens":999999}""")]
    [InlineData("""{"stream":true}""")]
    [InlineData("""{"tools":[{"type":"file_search"}]}""")]
    [InlineData("""{"tools":[{"type":"function","function":{"name":"bad","parameters":{"type":"object","$ref":"file:///missing"}}}]}""")]
    [InlineData("""{"tools":[{"type":"function","function":{"name":"bad","parameters":{"type":"object","properties":{"p":{"type":"string","$ref":"https://example.invalid"}}}}}]}""")]
    [InlineData("""{"tools":[{"type":"function","function":{"name":"bad name","parameters":{"type":"object"}}}]}""")]
    [InlineData("""{"tools":[{"type":"function","function":{"name":"bad","parameters":{"type":"object","required":["absent"]}}}]}""")]
    [InlineData("""{"multimodal_data":["a"]}""")]
    [InlineData("""{"chat_template_kwargs":{"enable_thinking":true}}""")]
    public async Task RejectsUnsupportedAgentFields(string fields)
    {
        using var service = Disconnected();
        var body = JsonElement.Parse(Prompt[..^1] + "," + fields[1..]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ChatAsync(body));
    }

    [Theory]
    [InlineData("""{"role":"user","content":[{"type":"image_url","image_url":{"url":"https://example.invalid/"}}]}""")]
    [InlineData("""{"role":"system","content":{"type":"file","path":"file:///missing"}}""")]
    [InlineData("""{"role":"user","content":"ok","images":["file:///missing"]}""")]
    [InlineData("""{"role":"user","content":[],"content":"ok"}""")]
    [InlineData("""{"role":"assistant","content":[],"tool_calls":[]}""")]
    [InlineData("""{"role":"tool","content":[{"type":"audio"}],"tool_call_id":"call_1"}""")]
    [InlineData("""{"role":"assistant","content":"","tool_calls":[{"id":"a","function":{"name":"unlisted","arguments":{}}}]}""")]
    [InlineData("""{"role":"developer","content":"ok"}""")]
    public async Task RejectsNonTextAndMalformedHistory(string message)
    {
        using var proxy = Disconnected();
        var body = JsonElement.Parse("""{"messages":[""" + message + "]}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => proxy.ChatAsync(body));
    }

    [Fact]
    public async Task RoutesOnlyThreeMethodsOverUnixSocket_AndRoundTripsAgentToolCalls()
    {
        var seen = new ConcurrentQueue<string>();
        var headers = new ConcurrentQueue<string>();
        JsonElement sent = default;
        var options = Options();
        options.MaxOutputTokens = int.MaxValue;
        await WithSocketAsync(async context =>
        {
            seen.Enqueue($"{context.Request.Method} {context.Request.Path}{context.Request.QueryString}");
            foreach (var key in context.Request.Headers.Keys) headers.Enqueue(key);
            if (context.Request.Path == "/health")
            {
                context.Response.Cookies.Append("model", "untrusted");
                await context.Response.WriteAsync("""{"status":"ok"}""");
            }
            else if (context.Request.Path == "/v1/models")
            {
                await context.Response.WriteAsync("""{"data":[{"id":"b4a-local","path":"private"}]}""");
            }
            else
            {
                using var request = await JsonDocument.ParseAsync(context.Request.Body);
                sent = request.RootElement.Clone();
                await context.Response.WriteAsync("""
                    {"model":"b4a-local","choices":[{"message":{"role":"assistant","content":null,
                      "tool_calls":[{"id":"call_2","type":"function","function":{"name":"query_component_catalog",
                        "arguments":"{\"section\":\"overview\"}"}}]}}],"usage":{"completion_tokens":13}}
                    """);
            }
        }, async proxy =>
        {
            Assert.True(await proxy.HealthCheckAsync());
            Assert.Equal("b4a-local", Assert.Single(await proxy.ListModelsAsync()).Name);
            var body = JsonElement.Parse("""
                {"scoped_token":"broker-only","model":"b4a-local","stream":false,
                 "messages":[{"role":"system","content":"instructions"},{"role":"user","content":"URL as text: https://example.invalid"},
                   {"role":"assistant","content":"","tool_calls":[{"id":"call_1","function":{"name":"query_component_catalog","arguments":{"section":"overview"}}}]},
                   {"role":"tool","tool_call_id":"call_1","content":"result"}],
                 "tools":[{"type":"function","function":{"name":"query_component_catalog","description":"catalog",
                   "parameters":{"type":"object","properties":{"section":{"type":"string","enum":["overview","example"]},
                     "page_ids":{"type":"array","items":{"type":"string","maxLength":64}}},"required":["section"]}}}]}
                """);
            var result = await proxy.ChatAsync(body, new BrokerTask
            {
                RuntimeDescriptor = """{"llm":{"default_model":"b4a-local","allow_model_override":false}}"""
            });
            Assert.Equal("b4a-local", result.Model);
            Assert.Equal(13, result.EvalCount);
            Assert.Equal("overview", Assert.Single(result.ToolCalls)!["function"]!["arguments"]!["section"]!.GetValue<string>());
        }, options);

        Assert.Equal(["GET /health", "GET /v1/models", "POST /v1/chat/completions"], seen.ToArray());
        Assert.DoesNotContain(headers, name => name.ToLowerInvariant() is "authorization" or "x-api-key" or "cookie" or "proxy-authorization");
        Assert.DoesNotContain("broker-only", sent.GetRawText());
        Assert.Equal("b4a-local", sent.GetProperty("model").GetString());
        Assert.False(sent.GetProperty("stream").GetBoolean());
        Assert.Equal(4096, sent.GetProperty("max_tokens").GetInt32());
        var call = sent.GetProperty("messages")[2].GetProperty("tool_calls")[0];
        Assert.Equal("function", call.GetProperty("type").GetString());
        Assert.Equal("""{"section":"overview"}""", call.GetProperty("function").GetProperty("arguments").GetString());
    }

    [Fact]
    public async Task CapsConfiguredTokensAndAllowsTextOnlyChat()
    {
        var options = Options();
        options.MaxOutputTokens = 32;
        options.SupportsToolCalling = false;
        await WithSocketAsync(async context =>
        {
            using var request = await JsonDocument.ParseAsync(context.Request.Body);
            Assert.Equal(32, request.RootElement.GetProperty("max_tokens").GetInt32());
            Assert.False(request.RootElement.TryGetProperty("tools", out _));
            await context.Response.WriteAsync(Reply);
        }, async proxy =>
        {
            var task = new BrokerTask { RuntimeDescriptor = """{"llm":{"supports_tool_calling":true}}""" };
            Assert.Throws<InvalidOperationException>(() => proxy.BuildRuntimeSpec(task));
            var result = await proxy.ChatAsync(JsonElement.Parse(Prompt));
            Assert.Equal("ok", result.Content);
            Assert.Empty(result.ToolCalls);
        }, options);
    }

    [Fact]
    public async Task RejectsRedirectsWithoutFollowingOrReturningUpstreamContents()
    {
        var requests = 0;
        await WithSocketAsync(async ctx =>
        {
            Interlocked.Increment(ref requests);
            ctx.Response.Redirect("/forbidden");
            await ctx.Response.WriteAsync("upstream-secret");
        }, async proxy =>
        {
            Assert.False(await proxy.HealthCheckAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() => proxy.ListModelsAsync());
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => proxy.ChatAsync(JsonElement.Parse(Prompt)));
            Assert.DoesNotContain("upstream-secret", error.Message);
        });
        Assert.Equal(3, requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AllRoutesBoundBufferedResponses(bool withLength)
    {
        var payload = new byte[LlmProxyService.IsolatedMaxResponseBytes + 1];
        await WithSocketAsync(async ctx =>
        {
            if (withLength) ctx.Response.ContentLength = payload.Length;
            await ctx.Response.StartAsync();
            await ctx.Response.Body.WriteAsync(payload);
        }, async proxy =>
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => proxy.HealthCheckAsync());
            await Assert.ThrowsAsync<HttpRequestException>(() => proxy.ListModelsAsync());
            await Assert.ThrowsAsync<HttpRequestException>(() => proxy.ChatAsync(JsonElement.Parse(Prompt)));
        });
    }

    [Theory]
    [InlineData("""{"model":"other","choices":[{"message":{"content":"ok"}}]}""")]
    [InlineData("""{"choices":[{"message":{"content":"ok"}}],"usage":{"completion_tokens":4097}}""")]
    [InlineData("""{"choices":[{"message":{"content":[{"type":"image_url"}]}}]}""")]
    [InlineData("""{"choices":[{"message":{"tool_calls":[{"id":"id","function":{"name":"unlisted","arguments":"{}"}}]}}]}""")]
    [InlineData("""{"choices":[{"message":{"content":"ok","content":"other"}}]}""")]
    [InlineData("""{"choices":[{"finish_reason":"length","message":{"content":"incomplete"}}]}""")]
    [InlineData("""{"choices":[{"message":{"content":"ok","toolCalls":[]}}]}""")]
    [InlineData("""{"error":"private","choices":[{"message":{"content":"ok"}}]}""")]
    [InlineData("""{"error":"private"}""")]
    public async Task RejectsInvalidModelOutput(string output)
    {
        await WithSocketAsync(context => context.Response.WriteAsync(output), async proxy =>
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => proxy.ChatAsync(JsonElement.Parse(Prompt)));
        });
    }

    [Fact]
    public async Task OnlyTheConfiguredModelMayBeAdvertised()
    {
        await WithSocketAsync(ctx => ctx.Response.WriteAsync("""{"data":[{"id":"b4a-local"},{"id":"other"}]}"""),
            async proxy => await Assert.ThrowsAsync<InvalidOperationException>(() => proxy.ListModelsAsync()));
    }

    [Theory]
    [InlineData(9, false, 1)]
    [InlineData(2, true, 1)]
    [InlineData(1, false, 256 * 1024)]
    public async Task RejectsUnsafeCallsEvenForAnOfferedTool(int count, bool duplicateId, int size)
    {
        var body = JsonElement.Parse("""
            {"messages":[{"role":"user","content":"query"}],
             "tools":[{"type":"function","function":{"name":"lookup","parameters":{
               "type":"object","properties":{"term":{"type":"string"}}}}}]}
            """);
        var calls = Enumerable.Range(0, count).Select(i => new
        {
            id = duplicateId ? "same" : $"id_{i}",
            type = "function",
            function = new { name = "lookup", arguments = new { term = new string('a', size) } }
        });
        var response = JsonSerializer.Serialize(new { choices = new[] { new { message = new { tool_calls = calls } } } });
        await WithSocketAsync(ctx => ctx.Response.WriteAsync(response), async proxy =>
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => proxy.ChatAsync(body));
        });
    }

    [Fact]
    public async Task TaskCanDisableButNotReenableToolCalling()
    {
        using var proxy = Disconnected();
        var task = new BrokerTask { RuntimeDescriptor = """{"llm":{"supports_tool_calling":false}}""" };
        Assert.False(proxy.BuildRuntimeSpec(task).SupportsToolCalling);
        var body = JsonElement.Parse("""
            {"messages":[{"role":"user","content":"query"}],
             "tools":[{"type":"function","function":{"name":"lookup","parameters":{"type":"object"}}}]}
            """);
        await Assert.ThrowsAsync<InvalidOperationException>(() => proxy.ChatAsync(body, task));
    }

    [Fact]
    public async Task LegacyOpenAiRetainsTypedClientAndAllowedModelOverrides()
    {
        using var http = new HttpClient(new LegacyHandler());
        using var proxy = new LlmProxyService(http, new LlmProxyOptions
        {
            Enabled = true,
            Provider = "openai",
            BaseUrl = "https://legacy.invalid/",
            ApiKey = "test-key"
        });
        var task = new BrokerTask { RuntimeDescriptor = """{"llm":{"allow_model_override":true}}""" };
        var body = JsonElement.Parse("""{"model":"agent-model","messages":[{"role":"user","content":"hi"}]}""");
        Assert.Equal("legacy-ok", (await proxy.ChatAsync(body, task)).Content);
    }

    private sealed class LegacyHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("https://legacy.invalid/v1/chat/completions", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer test-key", request.Headers.Authorization!.ToString());
            var body = JsonElement.Parse(await request.Content!.ReadAsStringAsync(ct));
            Assert.Equal("agent-model", body.GetProperty("model").GetString());
            return new HttpResponseMessage
            {
                Content = new StringContent("""{"choices":[{"message":{"content":"legacy-ok"}}]}""")
            };
        }
    }

    [Fact]
    public async Task MissingSocketIsAnError_NotAFallback()
    {
        using var service = Disconnected();
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => service.ChatAsync(JsonElement.Parse(Prompt)));
        Assert.IsType<SocketException>(error.InnerException);
    }

    private static LlmProxyService Disconnected() =>
        new(Options(), new UnixDomainSocketEndPoint(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName())));

    private static async Task WithSocketAsync(RequestDelegate handler, Func<LlmProxyService, Task> exercise, LlmProxyOptions? options = null)
    {
        var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        using var server = new HostBuilder().ConfigureWebHost(web => web
            .UseKestrel(kestrel => kestrel.ListenUnixSocket(path))
            .Configure(app => app.Run(handler))).Build();
        try
        {
            await server.StartAsync();
            using var proxy = new LlmProxyService(options ?? Options(), new UnixDomainSocketEndPoint(path));
            await exercise(proxy);
        }
        finally
        {
            await server.StopAsync();
            File.Delete(path);
        }
    }
}
