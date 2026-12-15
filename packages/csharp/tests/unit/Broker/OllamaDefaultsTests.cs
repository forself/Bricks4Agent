using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Broker.Services;
using BrokerCore.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Unit.Tests.Helpers;

namespace Unit.Tests.Broker;

public sealed class OllamaDefaultsTests
{
    private const string Model = "qwen4:35b-a3b-q4_K_M";

    [Fact]
    public void UnconfiguredServicesUseTheExactLocalTag()
    {
        Assert.Equal(Model, new AgentRuntimeSpec().DefaultModel);
        Assert.Equal(Model, new LlmProxyOptions().DefaultModel);
        Assert.Equal(Model, new HighLevelLlmOptions().DefaultModel);
        var rag = new RagPipelineOptions();
        Assert.Equal(Model, rag.QueryRewriteModel);
        Assert.Equal(Model, rag.RerankModel);
        Assert.Equal(Model, rag.FallbackModel);
    }

    [Fact]
    public void BrokerSettingsAndExecutionAliasesUseTheSameLocalModel()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "broker", "Broker.csproj")))
            root = root.Parent;
        Assert.NotNull(root);
        IConfiguration Load(string name) => new ConfigurationBuilder()
            .SetBasePath(Path.Combine(root.FullName, "broker")).AddJsonFile(name).Build();

        var settings = Load("appsettings.json");
        Assert.Equal("bge-m3", settings["Embedding:Model"]);
        Assert.Equal(Model, settings["RagPipeline:QueryRewriteModel"]);
        Assert.Equal(Model, settings["RagPipeline:RerankModel"]);
        Assert.Equal(Model, settings["RagPipeline:FallbackModel"]);
        Assert.Equal(Model, settings["LlmProxy:DefaultModel"]);
        Assert.Equal(Model, settings["HighLevelLlm:DefaultModel"]);
        Assert.Equal(Model, Load("appsettings.Development.example.json")["HighLevelLlm:DefaultModel"]);

        var policy = settings.GetSection("HighLevelExecutionModelPolicy").Get<HighLevelExecutionModelPolicyOptions>()!;
        foreach (var alias in new[] { "execution-default", "execution-strong" })
        {
            var entry = Assert.Single(policy.Catalog, item => item.Alias == alias);
            Assert.Equal("ollama", entry.Provider);
            Assert.Equal(Model, entry.Model);
        }
    }

    [Fact]
    public async Task RagDisablesThinkingForBothJsonArrays()
    {
        var handler = new Capture(
            new { response = """["refund","return"]""" },
            new { response = """[{"index":2,"score":9}]""" });
        using var http = new HttpClient(handler);
        var rag = new RagPipelineService(new(), null, http);

        var rewrite = await rag.RewriteQueryAsync("refund");
        var ranked = await rag.RerankAsync("refund", [new() { Content = "unrelated" }, new() { Content = "return" }]);

        Assert.Contains("return", rewrite.ExpandedTerms);
        Assert.Equal("return", ranked[0].Content);
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, request => AssertOllama(request, "/api/generate"));
    }

    [Fact]
    public async Task ProxyKeepsToolCallsWithoutAcceptingModelOrThinkingOverrides()
    {
        var call = new { function = new { name = "lookup", arguments = new { id = 7 } } };
        var handler = new Capture(new { message = new { tool_calls = new[] { call } } });
        using var http = new HttpClient(handler);
        using var proxy = new LlmProxyService(http, new() { Enabled = true });
        using var body = JsonDocument.Parse("""
            {"model":"untrusted","think":true,"messages":[{"role":"user","content":"lookup"}],
             "tools":[{"type":"function","function":{"name":"lookup","parameters":{"type":"object"}}}]}
            """);

        var result = await proxy.ChatAsync(body.RootElement);

        Assert.Equal(Model, proxy.BuildRuntimeSpec().DefaultModel);
        var sent = Assert.Single(handler.Requests);
        AssertOllama(sent, "/api/chat");
        Assert.Equal("lookup", sent.Body.GetProperty("tools")[0].GetProperty("function").GetProperty("name").GetString());
        Assert.Equal(7, Assert.Single(result.ToolCalls)!["function"]!["arguments"]!["id"]!.GetValue<int>());
    }

    [Fact]
    public async Task LineChatKeepsTheClosedJsonSchemaWithThinkingOff()
    {
        const string fact = """{"subject":"Train","attribute":"departure","value":"09:15"}""";
        var handler = new Capture(new { message = new { content = fact } });
        using var db = TestDb.CreateInMemory();
        using var http = new HttpClient(handler);
        using var gateway = new LineChatGateway(new() { RagEnabled = false }, new(), HighLevelFactory(http),
            db, null!, null!, NullLogger<LineChatGateway>.Instance);

        var result = await gateway.ChatAsync("test", "When does the train leave?");

        Assert.Null(result.Error);
        var sent = Assert.Single(handler.Requests);
        AssertOllama(sent, "/api/chat");
        var schema = sent.Body.GetProperty("format");
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(3, schema.GetProperty("required").GetArrayLength());
    }

    [Theory]
    [InlineData("code_gen")]
    [InlineData("doc_gen")]
    public async Task ArtifactPromptsDisableThinking(string taskType)
    {
        var handler = new Capture(new { message = new { content = "<html><body>Example</body></html>" } });
        using var http = new HttpClient(handler);
        var factory = HighLevelFactory(http);
        var draft = new HighLevelTaskDraft
        {
            TaskType = taskType, OriginalMessage = "Example", ManagedPaths = new() { ProjectRoot = "unused" }
        };
        // No release gate: stop before any file creation or delivery.
        var delivery = new LineArtifactDeliveryService(null!, null!, null!, NullLogger<LineArtifactDeliveryService>.Instance);
        var message = taskType == "code_gen"
            ? (await new HighLevelCodeArtifactService(new(), null!, delivery, factory, NullLogger<HighLevelCodeArtifactService>.Instance)
                .GenerateAndDeliverAsync(draft, new(), "test")).Message
            : (await new HighLevelDocumentArtifactService(new(), null!, null!, delivery, factory, NullLogger<HighLevelDocumentArtifactService>.Instance)
                .GenerateAndDeliverAsync(draft, new())).Message;

        Assert.Equal("semantic_release_unavailable", message);
        AssertOllama(Assert.Single(handler.Requests), "/api/chat");
    }

    [Fact]
    public async Task ExplicitOpenAiProviderKeepsItsOwnModelAndProtocol()
    {
        var handler = new Capture(new { choices = new[] { new { message = new { content = "ok" } } } });
        using var http = new HttpClient(handler);
        using var proxy = new LlmProxyService(http, new() { Enabled = true, Provider = "openai", DefaultModel = "custom" });
        using var body = JsonDocument.Parse("""{"messages":[{"role":"user","content":"ping"}]}""");

        Assert.Equal("ok", (await proxy.ChatAsync(body.RootElement)).Content);
        var sent = Assert.Single(handler.Requests);
        Assert.Equal("/v1/chat/completions", sent.Path);
        Assert.Equal("custom", sent.Body.GetProperty("model").GetString());
        Assert.False(sent.Body.TryGetProperty("think", out _));
    }

    private static IHttpClientFactory HighLevelFactory(HttpClient http)
    {
        http.BaseAddress = new Uri("http://localhost/");
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient("high-level-llm").Returns(http);
        return factory;
    }

    private static void AssertOllama((string Path, JsonElement Body) request, string path)
    {
        Assert.Equal(path, request.Path);
        Assert.Equal(Model, request.Body.GetProperty("model").GetString());
        Assert.False(request.Body.GetProperty("think").GetBoolean());
        Assert.False(request.Body.GetProperty("stream").GetBoolean());
    }

    private sealed class Capture(params object[] replies) : HttpMessageHandler
    {
        public List<(string Path, JsonElement Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Requests.Add((request.RequestUri!.AbsolutePath, body));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(replies[Requests.Count - 1]) };
        }
    }
}
