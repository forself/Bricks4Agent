using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BrokerCore.Services;
using LineWorker;
using Microsoft.Extensions.Logging.Abstractions;

namespace Unit.Tests.Workers.LineWorker;

public class LineWorkPackageTests
{
    private const string Owner = "Uabcdef0123456789abcdef0123456789";
    private const string Other = "U11111111111111111111111111111111";
    private const string Token = "0123456789abcdef0123456789abcdef";
    private const string Next = "22222222222222222222222222222222";
    private const string Media = "33333333333333333333333333333333";
    private const string Confirm = "work:confirm:" + Token;
    private const string Cancel = "work:cancel:" + Token;
    private const long Now = 1797000000123;

    [Theory]
    [InlineData("confirm", "確認工作包")]
    [InlineData("cancel", "取消工作包")]
    public async Task FullPreviewThenPrivateOneShotDecisionSignedForBroker(string action, string label)
    {
        using var chat = new Chat();
        var preview = "工作包\n1. 搜尋\n1.1 整理\n".PadRight(4598, '字') + "終點";
        chat.Preview(Token, preview);
        await chat.Text("先搜尋再整理");
        Assert.Equal(2, chat.Pushes.Count);
        Assert.Equal(preview, chat.Pushes[0].GetProperty("text").GetString());
        Assert.Equal(["確認工作包", "取消工作包"], chat.Labels);
        var data = chat.Button(label);
        Assert.Equal($"work:{action}:{Token}", data);
        await chat.Press(data, timestamp: Now + 1200);
        await chat.Press(data, timestamp: Now + 1200);
        await chat.Press(action == "confirm" ? Cancel : Confirm);

        Assert.Equal(["先搜尋再整理", $"/工作包 {Token} {action}"], chat.Commands);
        var decision = chat.Processed.Last();
        Assert.Equal(Owner, decision.GetProperty("user_id").GetString());
        Assert.Equal(Now + 1200, decision.GetProperty("event_ms").GetInt64());
        Assert.All(chat.Pushes.Skip(2), push => Assert.DoesNotContain(Token, push.GetRawText()));
        Assert.True(chat.AllRequestsSigned);
    }

    [Fact]
    public async Task InvalidSignaturesAreRejectedBeforeParsingAndDoNotConsumeTheCard()
    {
        using var chat = new Chat();
        chat.Preview();
        await chat.Text("查詢");
        var body = Chat.Event(true, Confirm);
        Assert.False(await chat.Accept(body, null));
        Assert.False(await chat.Accept(body, Chat.Sign(Chat.Event(true, Cancel))));
        Assert.False(await chat.Accept([0xEF, 0xBB, 0xBF, .. body], Chat.Sign(body)));
        Assert.False(await chat.Accept("not json"u8.ToArray(), Chat.Sign(body)));
        Assert.Single(chat.Commands);
        await chat.Press(Confirm);
        Assert.Equal($"/工作包 {Token} confirm", chat.Commands.Last());
    }

    [Fact]
    public async Task InvalidOrForgedClicksAndTypedCommandsCannotAuthorizeOrConsume()
    {
        using var chat = new Chat();
        await chat.Press(Confirm);
        chat.Preview();
        await chat.Text("查詢");
        foreach (var text in new[] { $"/工作包 {Token} confirm", $" \t/工作包\n{Token} cancel", $"／工作包 {Token} confirm", Confirm, Cancel })
            await chat.Text(text);
        await chat.Text($"/工作包 {Token} cancel", origin: "group");
        foreach (var data in new[] { Confirm + "\n", " " + Confirm, Confirm + "a", Confirm[..^1],
            "work:confirm:" + Token.ToUpperInvariant(), "work:cancel:" + Next, "work:approve:" + Token, Confirm + ":cancel" })
            await chat.Press(data);
        await chat.Press(Confirm, user: Other);
        await chat.Press(Confirm, origin: "group");
        await chat.Press(Cancel, origin: "room");
        var redelivery = Chat.Event(true, Confirm, redelivered: true);
        Assert.True(await chat.Accept(redelivery, Chat.Sign(redelivery)));
        await chat.Press(Confirm, timestamp: 0);
        await chat.Press(Confirm, timestamp: Now - 1);
        await chat.Press(Confirm, timestamp: Now + 60_000);
        Assert.Single(chat.Commands);
        await chat.Press(Cancel);
        Assert.Equal(["查詢", $"/工作包 {Token} cancel"], chat.Commands);
    }

    [Fact]
    public async Task OnlyLatestPreviewCanBeUsedAndRepeatedBrokerResponsesDoNotRearm()
    {
        using var chat = new Chat();
        chat.Preview();
        await chat.Text("第一版");
        chat.Preview(Next);
        await chat.Text("第二版");
        chat.Preview();
        await chat.Text("重送第一版");
        await chat.Press(Confirm);
        chat.Preview(Next);
        await chat.Press("work:confirm:" + Next);
        await chat.Press("work:cancel:" + Next);
        Assert.Equal(["第一版", "第二版", "重送第一版", $"/工作包 {Next} confirm"], chat.Commands);
        Assert.Equal(4, chat.Pushes.Count);
    }

    [Fact]
    public async Task ExpiryCannotBeBypassedWithAnEarlierClickTimestamp()
    {
        using var chat = new Chat();
        chat.Preview();
        await chat.Text("查詢");
        chat.Clock.Advance(TimeSpan.FromMinutes(10));
        await chat.Press(Confirm);
        await chat.Press(Cancel, timestamp: Now + 600_000);
        Assert.Single(chat.Commands);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task FailedPreviewOrButtonsNeverAuthorize(int failAt)
    {
        using var chat = new Chat { FailPushAt = failAt };
        chat.Preview();
        await chat.Text("查詢");
        Assert.Equal(failAt, chat.Pushes.Count);
        Assert.Equal("text", chat.Pushes[0].GetProperty("type").GetString());
        await chat.Press(Confirm);
        await chat.Press(Cancel);
        Assert.Single(chat.Commands);
    }

    [Fact]
    public async Task NeverInferTokenFromTextOrAuthorizeMalformedPreview()
    {
        using var chat = new Chat();
        foreach (var token in new object[] { 123, "", " " + Token, Token[..31], Token + "\n", Token + "0", Token.ToUpperInvariant() })
        {
            chat.Preview(token);
            await chat.Text("查詢");
        }
        foreach (var preview in new[] { "", "  ", new string('字', 4601), "工作包 " + Token })
        {
            chat.Preview(Token, preview);
            await chat.Text("查詢");
        }
        chat.Response = new { data = new { reply = "一般回覆 " + Confirm } };
        await chat.Text("請說明 " + Confirm);
        Assert.Equal("一般回覆 " + Confirm, chat.Pushes.Last().GetProperty("text").GetString());
        chat.Response = new { data = new { reply = "一般回覆", work_package_token = (string?)null } };
        await chat.Text("請說明");
        Assert.Equal("一般回覆", chat.Pushes.Last().GetProperty("text").GetString());
        Assert.All(chat.Pushes, push => Assert.Equal("text", push.GetProperty("type").GetString()));
        await chat.Press(Confirm);
        Assert.DoesNotContain(chat.Commands, command => command.StartsWith("/工作包", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, "user")]
    [InlineData(true, "group")]
    [InlineData(true, "room")]
    public async Task UnsignedBrokerRequestsAndGroupMessagesCannotIssueCards(bool signed, string origin)
    {
        using var chat = new Chat(signed: signed);
        chat.Preview();
        await chat.Text("查詢", origin: origin);
        await chat.Press(Confirm);
        Assert.Empty(chat.Pushes);
        Assert.Single(chat.Commands);
    }

    [Theory]
    [InlineData("/圖片 海邊")]
    [InlineData("/影片 3 海邊")]
    [InlineData("/街景VR 台北")]
    public async Task AllowedMediaPreviewBypassesPendingDurationMenuWithoutChangingIt(string command)
    {
        using var chat = new Chat(allowed: Owner);
        chat.Preview();
        await chat.Text(command);
        var cancel = chat.Button("取消工作包");
        await chat.Text("生成短片");
        await chat.Press(cancel);
        await chat.Text("3 秒");
        await chat.Text("日出");
        Assert.Equal([command, $"/工作包 {Token} cancel", "/影片 3 日出"], chat.Commands);
        Assert.True(chat.AllRequestsSigned);
    }

    [Theory]
    [InlineData("subject")]
    [InlineData("scene")]
    [InlineData("action")]
    public async Task MediaAnswerCanProduceWorkPackageAndPendingEditDoesNotInterceptIt(string field)
    {
        using var chat = new Chat(allowed: Owner);
        await chat.Notify("media_question_" + field, Media);
        chat.Preview();
        await chat.Text("補充資料");
        var confirm = chat.Button("確認工作包");
        await chat.Notify("media_proposal_video", Next);
        await chat.Press(chat.Button("修改場景"));
        await chat.Text($"/工作包 {Token} cancel");
        await chat.Press(confirm);
        await chat.Text("海邊");
        Assert.Equal([$"/媒體提案 {Media} {field} 補充資料", $"/工作包 {Token} confirm", $"/媒體提案 {Next} scene 海邊"], chat.Commands);
        Assert.True(chat.AllRequestsSigned);
    }

    [Fact]
    public async Task MediaProposalTokenInPreviewIsNeverDisplayedOrSilentlyRedactedForApproval()
    {
        using var chat = new Chat(allowed: Owner);
        await chat.Notify("media_question_subject", Media);
        chat.Preview(Token, "補充主體：" + Media);
        await chat.Text("湖面");
        await chat.Press(Confirm);
        Assert.Single(chat.Commands);
        Assert.Equal("text", chat.Pushes.Last().GetProperty("type").GetString());
        Assert.DoesNotContain(Media, chat.Pushes.Last().GetRawText());
        Assert.DoesNotContain(Token, chat.Pushes.Last().GetRawText());
    }

    [Theory]
    [InlineData("生成圖片", "/圖片 台北")]
    [InlineData("生成短片", "/影片 3 台北")]
    [InlineData("地標生成 VR", "/街景VR 台北")]
    public async Task PreviewFromMenuDoesNotRequireCopyingACommand(string menu, string expected)
    {
        using var chat = new Chat(allowed: Owner);
        await chat.Text(menu);
        if (menu == "生成短片") await chat.Text("3 秒");
        chat.Preview();
        await chat.Text("台北");
        await chat.Press(chat.Button("確認工作包"));
        Assert.Equal([expected, $"/工作包 {Token} confirm"], chat.Commands);
        Assert.True(chat.AllRequestsSigned);
    }

    [Theory]
    [InlineData("/圖片 台北")]
    [InlineData("/影片 3 台北")]
    [InlineData("/街景VR 台北")]
    public async Task PublicMediaExemptionCannotIssueOrAuthorizeWorkForAnUnlistedUser(string command)
    {
        using var chat = new Chat(allowed: Other);
        chat.Preview();
        await chat.Text(command);
        await chat.Press(Confirm);
        await chat.Press(Cancel);
        Assert.Equal([command], chat.Commands);
        var notice = Assert.Single(chat.Pushes);
        Assert.Equal("text", notice.GetProperty("type").GetString());
        Assert.DoesNotContain(Token, notice.GetRawText());
    }

    [Theory]
    [InlineData("/clear", "DELETE /dev/conversations/" + Owner)]
    [InlineData("/status", "GET /dev/system/status")]
    public async Task LocalControlMustBeTheEntireMessage(string command, string expectedRequest)
    {
        using var chat = new Chat(allowed: Owner);
        foreach (var suffix in new[] { " 請順便查詢", "\t操作", "\r\n/clear", "\u3000其他文字", "\n", " " })
            await chat.Text(command + suffix);
        await chat.Text(" " + command);
        Assert.Empty(chat.LocalRequests);
        Assert.Empty(chat.Commands);
        Assert.Empty(chat.Pushes);
        await chat.Text(command);
        Assert.Equal([expectedRequest], chat.LocalRequests);
        Assert.Empty(chat.Commands);
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.FromUnixTimeMilliseconds(Now);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan time) => _now += time;
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request);
    }

    private sealed class Chat : IDisposable
    {
        private const string ProcessPath = "/api/v1/high-level/line/process";
        private const string Secret = "line-test-secret";
        private readonly LineApiClient _api;
        private readonly WebhookReceiver _receiver;
        private readonly InboundDispatcher _dispatcher;
        private readonly List<object> _notifications = [];
        private readonly WorkerIdentityAuthService _auth = new(new WorkerIdentityAuthOptions
        {
            Enforce = true,
            Credentials = [new() { WorkerType = "line-worker", KeyId = "test", SharedSecret = "worker-test-secret" }],
            HttpRoutes = [new() { WorkerType = "line-worker", Paths = [ProcessPath] }]
        }, new WorkerAuthNonceStore());
        public readonly TestClock Clock = new();
        public readonly List<JsonElement> Pushes = [];
        public readonly List<JsonElement> Processed = [];
        public readonly List<string> LocalRequests = [];
        public string[] Commands => Processed.Select(p => p.GetProperty("message").GetString()!).ToArray();
        public object? Response { get; set; }
        public int FailPushAt { get; init; }
        public bool AllRequestsSigned { get; private set; } = true;
        private IEnumerable<JsonElement> Actions => Pushes.Last().GetProperty("contents").GetProperty("body")
            .GetProperty("contents").EnumerateArray().Skip(1).Select(x => x.GetProperty("action"));
        public string[] Labels => Actions.Select(x => x.GetProperty("label").GetString()!).ToArray();

        public Chat(string allowed = "", bool signed = true)
        {
            _api = new LineApiClient("test", Secret, new Handler(async request =>
            {
                var push = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync());
                if (push.GetProperty("to").GetString() != Owner) return new HttpResponseMessage(HttpStatusCode.Forbidden);
                Pushes.AddRange(push.GetProperty("messages").EnumerateArray());
                return Pushes.Count == FailPushAt ? new HttpResponseMessage(HttpStatusCode.BadRequest) : Ok(new { });
            }));
            _receiver = new WebhookReceiver(43213, "localhost", _api, Path.GetTempPath(), "http://localhost", NullLogger.Instance);
            _dispatcher = new InboundDispatcher(_receiver, _api, allowed, "https://broker.test",
                NullLogger.Instance, workerKeyId: "test", workerSharedSecret: signed ? "worker-test-secret" : "",
                brokerHandler: new Handler(Broker), timeProvider: Clock);
        }

        public string Button(string label)
        {
            var action = Actions.Single(x => x.GetProperty("label").GetString() == label);
            Assert.Equal("postback", action.GetProperty("type").GetString());
            if (action.TryGetProperty("displayText", out var display)) Assert.Equal(label, display.GetString());
            return action.GetProperty("data").GetString()!;
        }

        public void Preview(object? token = null, string preview = "工作包\n1. 生成")
            => Response = new { success = true, data = new { reply = preview, work_package_token = token ?? Token } };

        public Task Notify(string mediaType, string token)
        {
            _notifications.Add(new { notificationId = Guid.NewGuid().ToString("N"), userId = Owner, mediaType, title = "補充資料", body = token });
            return Invoke(_dispatcher, "DispatchPendingNotifications", CancellationToken.None);
        }

        public static byte[] Event(bool button, string text, string userId = Owner, string origin = "user", long timestamp = Now,
            bool redelivered = false)
            => JsonSerializer.SerializeToUtf8Bytes(new { events = new[] { new
            {
                type = button ? "postback" : "message", source = new { type = origin, userId }, timestamp,
                deliveryContext = new { isRedelivery = redelivered },
                postback = new { data = text }, message = new { id = "123", type = "text", text }
            } } });

        public static string Sign(byte[] body) =>
            Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), body));

        public async Task<bool> Accept(byte[] body, string? signature)
        {
            var accepted = await (Task<bool>)Invoke(_receiver, "AcceptSignedWebhook", (ReadOnlyMemory<byte>)body, signature, CancellationToken.None);
            while (_receiver.InboundQueue.TryDequeue(out var message))
                await Invoke(_dispatcher, "ProcessMessage", message, CancellationToken.None);
            return accepted;
        }

        public Task Text(string text, string origin = "user") => Send(Event(false, text, origin: origin));
        public Task Press(string data, string user = Owner, string origin = "user", long timestamp = Now)
            => Send(Event(true, data, user, origin, timestamp));
        private async Task Send(byte[] body) => Assert.True(await Accept(body, Sign(body)));

        private static Task Invoke(object target, string method, params object?[] args) =>
            (Task)target.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args)!;

        private async Task<HttpResponseMessage> Broker(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.StartsWith("/dev/", StringComparison.Ordinal))
            {
                LocalRequests.Add($"{request.Method} {path}");
                return Ok(new { status = "ok", services = new { llm = new { ok = true, model = "test" } }, database = new { conversations = 1 } });
            }
            if (path == "/api/v1/high-level/line/notifications/pending")
            {
                var response = Ok(new { data = new { notifications = _notifications } });
                _notifications.Clear();
                return response;
            }
            if (path == "/api/v1/high-level/line/notifications/complete") return Ok(new { });
            if (path != ProcessPath) return new HttpResponseMessage(HttpStatusCode.NotFound);
            var body = await request.Content!.ReadAsStringAsync();
            Processed.Add(JsonSerializer.Deserialize<JsonElement>(body));
            string Header(string key) => request.Headers.TryGetValues(key, out var values) ? values.Single() : "";
            AllRequestsSigned &= request.Method == HttpMethod.Post &&
                DateTimeOffset.TryParse(Header(WorkerIdentityHeaders.Timestamp), out var timestamp) &&
                _auth.ValidateHttpRequest(new WorkerHttpAuthRequest
                {
                    WorkerType = Header(WorkerIdentityHeaders.WorkerType), KeyId = Header(WorkerIdentityHeaders.KeyId),
                    Method = request.Method.Method, Path = path, Body = body, Timestamp = timestamp,
                    Nonce = Header(WorkerIdentityHeaders.Nonce), Signature = Header(WorkerIdentityHeaders.Signature)
                }).IsAuthorized;
            var result = Response ?? new { data = new { reply = "收到 " + Token, follow_up_messages = new[] { "後續 " + Token } } };
            Response = null;
            return Ok(result);
        }

        private static HttpResponseMessage Ok(object value) =>
            new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value)) };

        public void Dispose()
        {
            _receiver.Dispose();
            _api.Dispose();
        }
    }
}
