using System.Net;
using System.Reflection;
using System.Text.Json;
using LineWorker;
using Microsoft.Extensions.Logging.Abstractions;

namespace Unit.Tests.Workers.LineWorker;

public class LineMediaProposalTests
{
    private const string Owner = "Uabcdef0123456789abcdef0123456789";
    private const string Other = "U11111111111111111111111111111111";
    private const string Token = "0123456789abcdef0123456789abcdef";
    private const string Next = "22222222222222222222222222222222";
    private const long ClickedAt = 1797000000123;

    [Fact]
    public async Task ShortVideoFromMenuToConfirmationUsesEveryNewVersionExactlyOnce()
    {
        using var chat = new Chat();
        const string final = "33333333333333333333333333333333";
        await chat.Text("常用請求");
        Assert.Contains("生成短片", chat.Labels);
        await chat.Text("生成短片");
        await chat.Text("3 秒");
        await chat.Text("日月潭的帆船");
        await chat.Notify("media_question_action", "希望帆船做什麼動作？");
        await chat.Text("向右航行");
        await chat.Notify("media_proposal_video", "帆船在日月潭向右航行，3 秒。", Next);
        var oldConfirm = chat.Data("確認派工");
        await chat.Press(chat.Data("修改場景"));
        await chat.Text("清晨的日月潭");
        await chat.Notify("media_proposal_video", "帆船在清晨的日月潭向右航行，3 秒。", final);
        var confirm = chat.Data("確認派工");
        await chat.Press(oldConfirm);
        await chat.Press(confirm, timestamp: ClickedAt + 3000);

        Assert.Equal(new[]
        {
            "/影片 3 日月潭的帆船",
            $"/媒體提案 {Token} action 向右航行",
            $"/媒體提案 {Next} scene 清晨的日月潭",
            $"/媒體提案 {final} confirm"
        }, chat.Commands.Select(x => x.GetProperty("message").GetString()));
        Assert.Equal(ClickedAt + 3000, chat.Commands.Last().GetProperty("event_ms").GetInt64());
    }

    [Theory]
    [InlineData("subject", "紅色帆船")]
    [InlineData("scene", "日月潭 清晨")]
    [InlineData("action", "緩緩向右移動")]
    public async Task QuestionAcceptsOneDirectAnswerWithoutCopyingAnything(string field, string answer)
    {
        using var chat = new Chat();
        var title = new string('問', 250);
        await chat.Notify("media_question_" + field, title);
        Assert.Equal("sent", chat.LastStatus);
        Assert.Equal(title, chat.CardTitle);
        Assert.Equal(["重新填寫", "取消提案"], chat.Labels);
        Assert.DoesNotContain(Token, chat.Last.GetProperty("altText").GetString());
        Assert.DoesNotContain(Token, chat.CardTitle);
        await chat.Text(answer, origin: "group");
        await chat.Text(answer, user: Other);
        Assert.Empty(chat.Commands);
        await chat.Text("  " + answer + "  ");
        await chat.Text("重複回覆");
        chat.AssertSingleCommand($"/媒體提案 {Token} {field} {answer}");
    }

    [Theory]
    [InlineData("image", "修改主體", "subject")]
    [InlineData("image", "修改場景", "scene")]
    [InlineData("video", "修改動作", "action")]
    public async Task FullCardRendersEntireProposalAndEditsOnlyTheSelectedField(string kind, string button, string field)
    {
        using var chat = new Chat();
        var title = ("主體：帆船\n場景：日月潭\n動作：向右移動\n片長：3 秒\n").PadRight(298, '字') + "\U0001F3AC" + new string('甲', 100);
        await chat.Notify("media_proposal_" + kind, title);
        Assert.Equal(400, title.Length);
        Assert.Equal(title, chat.CardTitle);
        var alt = chat.Last.GetProperty("altText").GetString()!;
        Assert.InRange(alt.Length, 1, 300);
        Assert.DoesNotContain('\uFFFD', alt);
        Assert.Equal(kind == "video"
            ? new[] { "確認派工", "修改主體", "修改場景", "修改動作", "取消提案" }
            : new[] { "確認派工", "修改主體", "修改場景", "取消提案" }, chat.Labels);
        await chat.Press(chat.Data(button));
        Assert.Empty(chat.Commands);
        Assert.Contains(button[2..], chat.CardTitle);
        await chat.Press(chat.Data("重新填寫"));
        await chat.Text("新描述");
        chat.AssertSingleCommand($"/媒體提案 {Token} {field} 新描述");
    }

    [Fact]
    public async Task ConfirmationIsBoundToCurrentPrivateCardAndOriginalClickTime()
    {
        using var chat = new Chat(allowAll: true);
        await chat.Notify("media_proposal_video", "主體：帆船\n場景：湖面\n動作：前進\n片長：3 秒");
        var confirm = chat.Data("確認派工");
        await chat.Press(confirm, origin: "group");
        await chat.Press(confirm, origin: "room");
        await chat.Press(confirm, user: Other);
        await chat.Press(confirm, timestamp: 0);
        await chat.Press(confirm + "\n");
        await chat.Press(confirm + ":extra");
        await chat.Press(confirm.Replace(Token, Token.ToUpperInvariant()));
        await chat.Text($"/媒體提案 {Token} confirm");
        await chat.Text($"/媒體提案 {Token} confirm", origin: "group");
        Assert.Empty(chat.Commands);
        await chat.Press(confirm, timestamp: ClickedAt);
        await chat.Press(confirm);
        chat.AssertSingleCommand($"/媒體提案 {Token} confirm");
        Assert.Equal(ClickedAt, chat.Commands.Single().GetProperty("event_ms").GetInt64());
    }

    [Theory]
    [InlineData("media_question_scene")]
    [InlineData("media_proposal_image")]
    [InlineData("media_proposal_video")]
    public async Task CancelConsumesCardAndClearsPendingInput(string type)
    {
        using var chat = new Chat();
        await chat.Notify(type, "取消測試");
        var cancel = chat.Data("取消提案");
        if (type != "media_question_scene") await chat.Press(chat.Data("修改主體"));
        await chat.Press(cancel);
        await chat.Text("不應再送出");
        await chat.Press(cancel);
        chat.AssertSingleCommand($"/媒體提案 {Token} cancel");
    }

    [Fact]
    public async Task InvalidAnswersDoNotConsumeTheQuestionOrForwardCommands()
    {
        using var chat = new Chat();
        await chat.Notify("media_question_subject", "請描述主體。");
        foreach (var invalid in new[] { "", "  ", "第一行\n/圖片 test", "回覆\r", "\n描述", "\n取消提案", "換\u2028行", "兩\u2029段",
            "不\t行", " /圖片 test", "?search 台北", "／影片 3 台北", "/照片VR", "/確認媒體 task_AB_CD", new string('字', 101) })
        {
            await chat.Text(invalid);
            Assert.Empty(chat.Commands);
            Assert.Contains("重新填寫", chat.Labels);
        }
        await chat.Press(chat.Data("重新填寫"));
        var valid = new string('字', 100);
        await chat.Text(valid);
        chat.AssertSingleCommand($"/媒體提案 {Token} subject {valid}");
    }

    [Fact]
    public async Task AnOlderCardOrRedeliveredNotificationCannotReplaceANewerDraft()
    {
        using var chat = new Chat();
        await chat.Notify("media_proposal_image", "第一版");
        var edit = chat.Data("修改主體");
        var confirm = chat.Data("確認派工");
        await chat.Press(edit);
        await chat.Notify("media_question_scene", "下一版請填場景", Next);
        var pushCount = chat.Pushes.Count;
        await chat.Notify("media_proposal_image", "第一版");
        Assert.Equal(pushCount, chat.Pushes.Count);
        await chat.Press(edit);
        await chat.Press(confirm);
        await chat.Text("海邊");
        chat.AssertSingleCommand($"/媒體提案 {Next} scene 海邊");
    }

    [Fact]
    public async Task ForgedButtonsCannotConfirmAQuestionOrAddAnActionToAnImage()
    {
        using var chat = new Chat();
        await chat.Notify("media_question_subject", "主體？");
        var retry = chat.Data("重新填寫");
        await chat.Press(retry.Replace(":subject", ":confirm"));
        await chat.Press(retry.Replace(":subject", ":scene"));
        await chat.Text("帆船");
        await chat.Notify("media_proposal_image", "湖面上的帆船", Next);
        await chat.Press(chat.Data("修改主體").Replace(":subject", ":action"));
        await chat.Text("移動");
        chat.AssertSingleCommand($"/媒體提案 {Token} subject 帆船");
    }

    [Fact]
    public async Task ExpiredDraftAndItsButtonsCannotSubmitAnything()
    {
        using var chat = new Chat();
        await chat.Notify("media_proposal_image", "提案");
        var confirm = chat.Data("確認派工");
        await chat.Press(chat.Data("修改場景"));
        chat.Clock.Advance(TimeSpan.FromMinutes(10));
        await chat.Text("海邊");
        await chat.Press(confirm);
        await chat.Notify("media_question_scene", "場景？", Next);
        chat.Clock.Advance(TimeSpan.FromMinutes(11));
        await chat.Poll();
        await chat.Text("不應送出");
        Assert.Empty(chat.Commands);
    }

    [Fact]
    public async Task InvalidNotificationsNeverFallBackToVisibleTextOrCreateDrafts()
    {
        using var chat = new Chat();
        foreach (var token in new[] { "", Token[..31], Token + "a", Token.ToUpperInvariant(), Token + "\n", " " + Token, Token + ":cancel" })
        {
            await chat.Notify("media_question_scene", "場景？", token);
            Assert.Equal("failed", chat.LastStatus);
        }
        await chat.Notify("media_question_unknown", "問題");
        await chat.Notify("media_proposal_unsupported", "提案");
        await chat.Notify("media_question_subject", new string('字', 251));
        await chat.Notify("media_proposal_video", new string('字', 401));
        await chat.Notify("media_proposal_video", Token);
        await chat.Notify("media_question_subject", "主體？", recipient: "C" + Token);
        await chat.Text("帆船");
        Assert.Empty(chat.Pushes);
        Assert.Empty(chat.Commands);
        Assert.All(chat.Completions, ack => Assert.Equal("failed", ack.GetProperty("status").GetString()));
    }

    [Fact]
    public async Task FailedPushDoesNotArmInputAndRetryCanDeliverWithoutEchoingToken()
    {
        using var chat = new Chat { FailPush = true };
        await chat.Notify("media_question_scene", "場景？");
        Assert.Equal("failed", chat.LastStatus);
        Assert.DoesNotContain(Token, chat.Completions.Last().GetRawText());
        await chat.Text("不應送出");
        Assert.Empty(chat.Commands);
        chat.FailPush = false;
        await chat.Notify("media_question_scene", "場景？");
        Assert.Equal("sent", chat.LastStatus);
        var before = chat.Pushes.Count;
        await chat.Text("海邊");
        chat.AssertSingleCommand($"/媒體提案 {Token} scene 海邊");
        Assert.Equal(before + 2, chat.Pushes.Count);
        Assert.All(chat.Pushes.Skip(before), push => Assert.DoesNotContain(Token, push.GetRawText()));
    }

    [Fact]
    public async Task LegacyVrApprovalStillUsesPrivateConfirmationWithOriginalTimestamp()
    {
        using var chat = new Chat();
        await chat.Notify("media_approval", "確認生成地標 VR？", "task_AB_CD");
        var confirm = chat.Data("確認派工");
        Assert.Equal("media:approve:task_AB_CD", confirm);
        await chat.Notify("media_question_scene", "場景？");
        await chat.Press(confirm, origin: "group");
        await chat.Press(confirm, timestamp: ClickedAt);
        chat.AssertSingleCommand("/確認媒體 task_AB_CD");
        Assert.Equal(ClickedAt, chat.Commands.Single().GetProperty("event_ms").GetInt64());
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.FromUnixTimeMilliseconds(ClickedAt);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request);
    }

    private sealed class Chat : IDisposable
    {
        private readonly LineApiClient _api;
        private readonly WebhookReceiver _receiver;
        private readonly InboundDispatcher _dispatcher;
        private readonly List<object> _notifications = [];
        public readonly List<JsonElement> Pushes = [];
        public readonly List<JsonElement> Commands = [];
        public readonly List<JsonElement> Completions = [];
        public readonly TestClock Clock = new();
        public bool FailPush { get; set; }
        public string? LastStatus => Completions.Last().GetProperty("status").GetString();
        public JsonElement Last => Pushes.Last().GetProperty("messages")[0];
        private JsonElement Contents => Last.GetProperty("contents").GetProperty("body").GetProperty("contents");
        public string CardTitle => Contents[0].GetProperty("text").GetString()!;
        private IEnumerable<JsonElement> Actions => Contents.EnumerateArray().Skip(1).Select(x => x.GetProperty("action"));
        public string[] Labels => Actions.Select(x => x.GetProperty("label").GetString()!).ToArray();

        public Chat(bool allowAll = false)
        {
            _api = new LineApiClient("test", "test", new Handler(async request =>
            {
                Pushes.Add(await ReadBody(request));
                return FailPush ? new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent(Token) } : Ok(new { });
            }));
            _receiver = new WebhookReceiver(43212, "localhost", _api, Path.GetTempPath(), "http://localhost", NullLogger.Instance);
            _dispatcher = new InboundDispatcher(_receiver, _api, allowAll ? "" : "not-on-list", "https://broker.test",
                NullLogger.Instance, brokerHandler: new Handler(Broker), timeProvider: Clock);
        }

        public string Data(string label)
        {
            var action = Actions.Single(x => x.GetProperty("label").GetString() == label);
            Assert.Equal("postback", action.GetProperty("type").GetString());
            if (action.TryGetProperty("displayText", out var display)) Assert.Equal(label, display.GetString());
            return action.GetProperty("data").GetString()!;
        }

        public void AssertSingleCommand(string expected)
        {
            var command = Assert.Single(Commands);
            Assert.Equal(Owner, command.GetProperty("user_id").GetString());
            Assert.Equal(expected, command.GetProperty("message").GetString());
        }

        public Task Notify(string mediaType, string title, string body = Token, string recipient = Owner)
        {
            _notifications.Add(new { notificationId = Guid.NewGuid().ToString("N"), userId = recipient, mediaType, title, body });
            return Poll();
        }

        public Task Poll() => Invoke(_dispatcher, "DispatchPendingNotifications", CancellationToken.None);
        public Task Text(string text, string user = Owner, string origin = "user") => Event(false, text, user, origin, ClickedAt);
        public Task Press(string data, string user = Owner, string origin = "user", long timestamp = ClickedAt)
            => Event(true, data, user, origin, timestamp);

        private async Task Event(bool button, string text, string userId, string origin, long timestamp)
        {
            var evt = new
            {
                type = button ? "postback" : "message", timestamp, source = new { type = origin, userId },
                postback = new { data = text }, message = new { type = "text", id = "123", text }
            };
            var raw = JsonSerializer.Serialize(new { events = new[] { evt } });
            await Invoke(_receiver, "ParseAndEnqueue", raw, CancellationToken.None);
            while (_receiver.InboundQueue.TryDequeue(out var inbound))
                await Invoke(_dispatcher, "ProcessMessage", inbound, CancellationToken.None);
        }

        private static Task Invoke(object target, string method, params object[] args) =>
            (Task)target.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args)!;

        private async Task<HttpResponseMessage> Broker(HttpRequestMessage request)
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/api/v1/high-level/line/notifications/pending":
                    var response = Ok(new { data = new { notifications = _notifications } });
                    _notifications.Clear();
                    return response;
                case "/api/v1/high-level/line/notifications/complete":
                    Completions.Add(await ReadBody(request));
                    return Ok(new { });
                case "/api/v1/high-level/line/process":
                    var command = await ReadBody(request);
                    Commands.Add(command);
                    var message = command.GetProperty("message").GetString()!;
                    var echo = message.StartsWith("/媒體提案 ", StringComparison.Ordinal) ? message.Split(' ')[1] : "";
                    return Ok(new { data = new { reply = "已收到 " + echo, follow_up_messages = new[] { "下一步 " + echo } } });
                default:
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        private static async Task<JsonElement> ReadBody(HttpRequestMessage request) =>
            JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync());
        private static HttpResponseMessage Ok(object value) =>
            new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value)) };

        public void Dispose()
        {
            _receiver.Dispose();
            _api.Dispose();
        }
    }
}
