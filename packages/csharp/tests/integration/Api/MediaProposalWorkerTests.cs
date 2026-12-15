using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Broker.Services;
using BrokerCore.Services;
using CacheProtocol;
using MediaProposalWorker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using WorkerSdk;
using Xunit;

namespace Integration.Tests.Api;

public class MediaProposalWorkerTests
{
    private static async Task<JsonElement> Ask(object args)
    {
        // Start with a fresh handler on every turn, including follow-ups.
        var result = await new MediaProposalHandler().ExecuteAsync("req", "media_propose",
            JsonSerializer.Serialize(args), "{}", CancellationToken.None);
        Assert.True(result.Success, result.Error);
        return JsonSerializer.Deserialize<JsonElement>(result.ResultPayload!);
    }

    private static void CheckQuestion(JsonElement response, string field)
    {
        Assert.Equal(3, response.EnumerateObject().Count());
        Assert.Equal("clarify", response.GetProperty("state").GetString());
        Assert.Equal(field, response.GetProperty("field").GetString());
        string question = response.GetProperty("question").GetString()!;
        Assert.InRange(question.Length, 1, 200);
        Assert.Contains("例如「", question);
        Assert.Contains("？", question);
    }

    private static void CheckDraft(JsonElement response, string subject, string scene, string? action = null)
    {
        Assert.Equal(action == null ? 3 : 4, response.EnumerateObject().Count());
        Assert.Equal("ready", response.GetProperty("state").GetString());
        Assert.Equal(subject, response.GetProperty("subject").GetString());
        Assert.Equal(scene, response.GetProperty("scene").GetString());
        if (action != null) Assert.Equal(action, response.GetProperty("action").GetString());
    }

    [Fact]
    public async Task VideoInterviewNeedsAllThreeAnswersAndDoesNotStoreOrAcceptSuggestions()
    {
        const string brief = "想要一段療癒的影片";
        var first = await Ask(new { kind = "video", seconds = 3, brief });
        CheckQuestion(first, "subject");
        Assert.Contains("白色紙船", first.GetProperty("question").GetString());
        const string subject = "藍色熱氣球", scene = "清晨的山谷", action = "緩緩上升";
        CheckQuestion(await Ask(new { kind = "video", seconds = 3, brief, subject }), "scene");
        CheckQuestion(await Ask(new { kind = "video", seconds = 3, brief, subject, scene }), "action");
        CheckDraft(await Ask(new { kind = "video", seconds = 3, brief, subject, scene, action }), subject, scene, action);
        CheckQuestion(await Ask(new { kind = "video", seconds = 3, brief, scene, action }), "subject");
    }

    [Theory]
    [InlineData("紅色帆船，平靜湖面，向右航行")]
    [InlineData("紅色帆船, 平靜湖面, 向右航行")]
    [InlineData("動作：向右航行；主體：紅色帆船；場景：平靜湖面")]
    [InlineData("背景:平靜湖面\r\n主角:紅色帆船\r\n動作:向右航行")]
    [InlineData("Subject=紅色帆船 scene=平靜湖面 Action=向右航行")]
    public async Task StructuredBriefIsReproducibleAndEachFieldCanBeOverridden(string brief)
    {
        CheckDraft(await Ask(new { args = new { kind = "video", brief, seconds = 10 } }),
            "紅色帆船", "平靜湖面", "向右航行");
        CheckDraft(await Ask(new { tool_args = new { kind = "video", brief, seconds = 1, subject = "白色帆船" } }),
            "白色帆船", "平靜湖面", "向右航行");
        CheckDraft(await Ask(new { kind = "video", brief, seconds = 5, scene = "深藍大海", action = "向左航行" }),
            "紅色帆船", "深藍大海", "向左航行");
    }

    [Theory]
    [InlineData("很美")]
    [InlineData("隨便")]
    [InlineData("好看")]
    [InlineData("療癒")]
    [InlineData("好看一點就好")]
    [InlineData("隨便，都可以")]
    [InlineData("隨便什麼都好啦")]
    [InlineData("給我一個好看的就可以")]
    [InlineData("很美、隨便、好看、療癒")]
    [InlineData("   ")]
    [InlineData("???")]
    public async Task VagueOverridesNeverFallBackToTheBrief(string vague)
    {
        const string brief = "紅色帆船，平靜湖面，向右航行";
        CheckQuestion(await Ask(new { kind = "image", brief, subject = vague }), "subject");
        CheckQuestion(await Ask(new { kind = "image", brief, scene = vague }), "scene");
        CheckQuestion(await Ask(new { kind = "video", seconds = 3, brief, action = vague }), "action");
    }

    [Fact]
    public async Task ImageNeverAsksForOrEmitsAction()
    {
        CheckQuestion(await Ask(new { kind = "image", brief = "主體：帆船" }), "scene");
        CheckDraft(await Ask(new { kind = "image", brief = "主體：帆船", scene = "湖面" }), "帆船", "湖面");
        CheckDraft(await Ask(new { kind = "image", brief = "很美的紅色帆船，湖面，向右航行" }), "很美的紅色帆船", "湖面");
    }

    [Theory]
    [InlineData("紅色帆船，，向右航行")]
    [InlineData("紅色帆船，隨便，向右航行")]
    [InlineData("主體：紅色帆船 場景： 動作：向右航行")]
    [InlineData("主體：紅色帆船；動作：向右航行")]
    [InlineData("場景：湖面；主體：紅色帆船；場景：海面；動作：向右航行")]
    public async Task IncompleteBriefCanBeReconstructedFromOnlyBriefAndExplicitAnswer(string brief)
    {
        CheckQuestion(await Ask(new { kind = "video", seconds = 5, brief }), "scene");
        CheckDraft(await Ask(new { kind = "video", seconds = 5, brief, scene = "河口" }), "紅色帆船", "河口", "向右航行");
    }

    [Fact]
    public async Task FieldAndBriefBoundariesDoNotSilentlyTruncate()
    {
        var subject = new string('帆', 100);
        var brief = new string('美', 2000);
        CheckDraft(await Ask(new { kind = "image", brief, subject, scene = "港口" }), subject, "港口");
        CheckQuestion(await Ask(new { kind = "image", brief = subject + "船，港口" }), "subject");
        CheckQuestion(await Ask(new { kind = "image", brief = "紅色\u202e帆船，港口" }), "subject");
        await Reject(JsonSerializer.Serialize(new { kind = "image", brief = brief + "美" }));
        foreach (string key in new[] { "subject", "scene", "action" })
        foreach (string value in new[] { subject + "船", "\n帆", "帆\r船", "船\u2028", "帆\u0085船", "帆\u2029船", "帆\u200b船", "帆\0船" })
            await Reject(JsonSerializer.Serialize(new Dictionary<string, object>
                { ["kind"] = "video", ["brief"] = "船", ["seconds"] = 3, [key] = value }));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("""{"args":null}""")]
    [InlineData("""{"brief":"湖面","kind":"audio"}""")]
    [InlineData("""{"kind":"image"}""")]
    [InlineData("""{"brief":" ","kind":"image"}""")]
    [InlineData("""{"brief":"船","kind":"video"}""")]
    [InlineData("""{"brief":"船","kind":"video","seconds":0}""")]
    [InlineData("""{"brief":"船","kind":"video","seconds":11}""")]
    [InlineData("""{"brief":"船","kind":"video","seconds":1.5}""")]
    [InlineData("""{"brief":"船","kind":"video","seconds":"3"}""")]
    [InlineData("""{"brief":"船","kind":"image","subject":false}""")]
    [InlineData("""{"brief":"\ud800","kind":"image"}""")]
    [InlineData("""{"brief":"船","kind":"image","subject":"船","subject":"橋"}""")]
    [InlineData("""{"brief":"船","kind":"image","confirm":true}""")]
    public async Task InvalidArgumentsAreTransportErrorsNotInterviewTurns(string payload) => await Reject(payload);

    private static async Task Reject(string payload)
    {
        var result = await new MediaProposalHandler().ExecuteAsync("req", "media_propose", payload, "{}", CancellationToken.None);
        Assert.False(result.Success);
        Assert.Null(result.ResultPayload);
        Assert.False(string.IsNullOrEmpty(result.Error));
    }

    [Fact]
    public void DefaultHostRequiresCredentials() =>
        Assert.Throws<InvalidOperationException>(() => MediaProposalHost.Create(
            new ConfigurationBuilder().Build(), NullLogger<WorkerHost>.Instance));

    [Fact]
    public async Task SignedHostAdvertisesOnlyThePublishedReadCapabilityAndHandlesItsRoute()
    {
        var specPath = Path.Combine(AppContext.BaseDirectory, "tool-specs", "media.propose", "tool.json");
        var spec = JsonSerializer.Deserialize<ToolSpecFile>(await File.ReadAllTextAsync(specPath))!;
        var binding = Assert.Single(spec.CapabilityBindings);
        Assert.Equal("media.propose", spec.ToolId);
        Assert.Equal(spec.ToolId, binding.CapabilityId);
        Assert.Equal("media_propose", binding.Route);
        Assert.Equal("read", spec.CapabilityTemplate!.ActionType);
        Assert.Equal("low", spec.CapabilityTemplate.RiskLevel);
        Assert.Equal("auto", spec.CapabilityTemplate.ApprovalPolicy);
        Assert.Equal("media-proposal-worker", spec.ExecutionRules.GetProperty("runtime_required").GetString());

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var secret = Guid.NewGuid().ToString("N");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Worker:BrokerHost"] = "127.0.0.1",
            ["Worker:BrokerPort"] = ((IPEndPoint)listener.LocalEndpoint).Port.ToString(),
            ["Worker:Auth:KeyId"] = "test",
            ["Worker:Auth:SharedSecret"] = secret
        }).Build();
        var host = MediaProposalHost.Create(config, NullLogger<WorkerHost>.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var running = host.RunAsync(ct);
        try
        {
            using var client = await listener.AcceptTcpClientAsync(ct);
            var stream = client.GetStream();
            var register = await ReadFrame(stream, OpCodes.WORKER_REGISTER, ct);
            var request = register.Deserialize<WorkerRegisterAuthRequest>(
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower })!;
            Assert.Equal("media-proposal-worker", request.WorkerType);
            Assert.Equal(binding.CapabilityId, Assert.Single(request.Capabilities));
            var verifier = new WorkerIdentityAuthService(new WorkerIdentityAuthOptions
            {
                Enforce = true,
                Credentials = [new() { WorkerType = "media-proposal-worker", KeyId = "test", SharedSecret = secret, Status = "active" }]
            }, new WorkerAuthNonceStore());
            Assert.True(verifier.ValidateWorkerRegister(request).IsAuthorized);
            await stream.WriteAsync(FrameCodec.Encode(OpCodes.WORKER_REGISTER_ACK, """{"ok":true}"""u8.ToArray()), ct);
            var command = new
            {
                request_id = "turn-1", capability_id = binding.CapabilityId, route = binding.Route,
                payload = """{"args":{"brief":"帆船，湖面","kind":"image"}}""", scope = "{}"
            };
            await stream.WriteAsync(FrameCodec.Encode(OpCodes.WORKER_EXECUTE, JsonSerializer.SerializeToUtf8Bytes(command)), ct);
            var result = await ReadFrame(stream, OpCodes.WORKER_RESULT, ct);
            Assert.Equal("turn-1", result.GetProperty("request_id").GetString());
            Assert.True(result.GetProperty("success").GetBoolean());
            CheckDraft(JsonSerializer.Deserialize<JsonElement>(result.GetProperty("result_payload").GetString()!), "帆船", "湖面");
        }
        finally
        {
            await timeout.CancelAsync();
            await running;
        }
    }

    private static async Task<JsonElement> ReadFrame(NetworkStream stream, byte opCode, CancellationToken ct)
    {
        var buffer = new byte[8192];
        int size = 0;
        while (true)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(size), ct);
            Assert.True(read > 0);
            size += read;
            if (!FrameCodec.TryParse(buffer.AsSpan(0, size), out var frame)) continue;
            Assert.Equal(opCode, frame.OpCode);
            return JsonSerializer.Deserialize<JsonElement>(frame.Payload.Span);
        }
    }
}
