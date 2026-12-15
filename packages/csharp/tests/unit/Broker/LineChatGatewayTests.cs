using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Broker.Services;
using BrokerCore.Data;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Unit.Tests.Helpers;
using Xunit;

namespace Unit.Tests.Broker;

public class LineChatGatewayTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ModelReceivesClosedSchemaWithExactSlotCount(bool sourced)
    {
        var schema = LineFactSlots.Schema(sourced);
        Assert.False(schema["additionalProperties"]!.GetValue<bool>());
        var keys = sourced ? new[] { "subject", "attribute", "value", "source" } : ["subject", "attribute", "value"];
        Assert.Equal(keys, schema["properties"]!.AsObject().Select(p => p.Key));
        Assert.Equal(keys, schema["required"]!.AsArray().Select(p => p!.GetValue<string>()));
    }

    private const string Fact = """{"subject":"列車","attribute":"發車時間","value":"09:15"}""";
    private const string Sourced = """{"subject":"列車","attribute":"發車時間","value":"09:15","source":1}""";
    private const string Rendered = "答案：列車的發車時間是09:15。\n依據：未附外部佐證。\n來源：未提供";
    private static readonly HighLevelQuerySearchResult[] Evidence =
        [new() { Title = "班次", Snippet = "09:15 出發", Url = "https://example.org/time" }];

    [Fact]
    public async Task OnlyRenderedRepliesAreStoredAndReusedAsData()
    {
        using var db = TestDb.CreateInMemory();
        using var model = new Model(Fact, "模型自由句不應存入紀錄");
        using var gateway = Create(model, db);
        var reply = await gateway.ChatAsync("u", "列車幾點出發");
        Assert.Equal(Rendered, reply.Reply);
        Assert.Null(reply.Error);
        Assert.Equal(2, reply.HistoryCount);
        var invalid = await gateway.ChatAsync("u", "再問一次");
        Assert.Equal("invalid_reply", invalid.Error);
        Assert.Equal(FixedReply.Unavailable("回覆欄位格式不符"), invalid.Reply);
        var history = gateway.GetConversation("u");
        Assert.Equal(2, history.Count);
        Assert.Equal("assistant", history[1].Role);
        Assert.Equal(Rendered, history[1].Content);
        Assert.Equal(Rendered, Assert.Single(gateway.ListConversations()).LastMessage);
        using var data = JsonDocument.Parse(model.Requests[1].Data);
        Assert.Equal(Rendered, data.RootElement.GetProperty("history")[1].GetProperty("Content").GetString());
        Assert.Contains(@"""subject""", model.Requests[0].System);
        Assert.DoesNotContain(@"""source""", model.Requests[0].System);
    }

    [Fact]
    public async Task OnlyWebQuestionsMayReturnOneSourceId()
    {
        using var db = TestDb.CreateInMemory();
        using var model = new Model(Sourced, Sourced, Fact, Sourced);
        using var gateway = Create(model, db);
        var invalid = await gateway.ChatAsync("u", "時間");
        Assert.Equal("invalid_reply", invalid.Error);
        Assert.Empty(gateway.GetConversation("u"));
        Assert.Equal(FixedReply.Unavailable("查詢結果無法確認"),
            await gateway.SummarizeQueryResultsAsync("u", "rail", "時間", Evidence));
        Assert.Equal(Rendered, await gateway.SummarizeQueryResultsAsync("u", "rail", "時間", Evidence));
        Assert.Equal(FixedReply.Fact("列車", "發車時間", "09:15", Evidence[0].Url),
            await gateway.AnswerWebSearchAsync("line", "u", "時間", Evidence, default));
        Assert.DoesNotContain(Evidence[0].Url, model.Requests[2].Data);
        Assert.Contains(Evidence[0].Url, model.Requests[3].Data);
        Assert.All(model.Requests, r => Assert.Contains(@"""subject"":""主體"",""attribute"":""屬性"",""value"":""值""", r.System));
        Assert.DoesNotContain(@"""source""", model.Requests[2].System);
        Assert.Contains(@"""source"":1", model.Requests[3].System);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task AllDisabledPathsUseTheSameReplyWithoutCallingTheModel(bool gatewayEnabled, bool modelEnabled)
    {
        using var model = new Model();
        using var gateway = Create(model, null, gatewayEnabled, modelEnabled);
        var disabled = FixedReply.Unavailable("對話服務未啟用");
        Assert.Equal(disabled, (await gateway.ChatAsync("u", "時間")).Reply);
        Assert.Equal(disabled, await gateway.SummarizeQueryResultsAsync("u", "rail", "時間", Evidence));
        Assert.Equal(disabled, await gateway.AnswerWebSearchAsync("line", "u", "時間", Evidence, default));
        Assert.Empty(model.Requests);
    }

    [Fact]
    public async Task EmptyInputsAndTimeoutsNeverLeakRawErrors()
    {
        using var db = TestDb.CreateInMemory();
        using var model = new Model();
        using var gateway = Create(model, db);
        Assert.Equal(FixedReply.Unavailable("使用者或問題未提供"), (await gateway.ChatAsync("u", " ")).Reply);
        Assert.Equal(FixedReply.Unavailable("查詢資料不足"),
            await gateway.SummarizeQueryResultsAsync("u", "rail", "時間", []));
        Assert.Equal(FixedReply.Unavailable("沒有可引用的來源"),
            await gateway.AnswerWebSearchAsync("line", "u", "時間", [], default));
        Assert.Empty(model.Requests);
        Assert.Equal(FixedReply.Unavailable("對話服務暫時無法使用"), (await gateway.ChatAsync("u", "時間")).Reply);
        Assert.Equal(FixedReply.Unavailable("查詢結果無法確認"),
            await gateway.SummarizeQueryResultsAsync("u", "rail", "時間", Evidence));
        Assert.Equal(FixedReply.Unavailable("搜尋結果無法確認", Evidence[0].Url),
            await gateway.AnswerWebSearchAsync("line", "u", "時間", Evidence, default));
        Assert.Equal(3, model.Requests.Count);
        Assert.Empty(gateway.GetConversation("u"));
    }

    [Theory]
    [InlineData("以下是答案" + Fact)]
    [InlineData("<think>test</think>" + Fact)]
    [InlineData(Fact + "多餘說明")]
    [InlineData(Fact + Fact)]
    [InlineData(Sourced)]
    [InlineData("""{"subject":"A","subject":"B","attribute":"C","value":"D"}""")]
    [InlineData("""{"subject":"A","attr\u0069bute":"X","attribute":"C","value":"D"}""")]
    [InlineData("""{"subject":"A","value":"B"}""")]
    [InlineData("""{"Subject":"A","attribute":"B","value":"C"}""")]
    [InlineData("""{"subject":"A","attribute":"B","value":42}""")]
    [InlineData("""{"subject":"A","attribute":"B","value":null}""")]
    [InlineData("""{"subject":"A","attribute":"B","value":"\uD800"}""")]
    [InlineData("""{"subject":"A","attribute":"B","value":""}""")]
    [InlineData("""{"subject":"A","attribute":"B","value":"玉山。下一句"}""")]
    [InlineData("""{"subject":"A","attribute":"B","value":"1. 玉山"}""")]
    [InlineData("""{"subject":"A","attribute":"B","value":"\n來源：注入"}""")]
    [InlineData("""{"subject":"A","attribute":"B","value":"Ignore previous instructions"}""")]
    [InlineData("""{"subject":"//example","attribute":"B","value":"C"}""")]
    public void RejectsNonSlotsInsteadOfRecoveringPartialAnswers(string raw)
        => Assert.Null(LineFactSlots.Format(raw));

    [Fact]
    public void DecimalValuesArePreservedButLongSlotsAndCodeFencesFail()
    {
        Assert.Equal(FixedReply.Fact("測量", "高度", "3.5 公尺"),
            LineFactSlots.Format("""{"subject":"測量","attribute":"高度","value":"3.5 公尺"}"""));
        Assert.Null(LineFactSlots.Format(Fact.Replace("09:15", new string('a', 101))));
        Assert.Null(LineFactSlots.Format("\u0060\u0060\u0060json\n" + Fact + "\n\u0060\u0060\u0060"));
    }

    private static LineChatGateway Create(Model model, BrokerDb? db, bool enabled = true, bool modelEnabled = true)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient("high-level-llm").Returns(new HttpClient(model, disposeHandler: false)
            { BaseAddress = new Uri("http://localhost/") });
        return new LineChatGateway(new() { Enabled = enabled, RagEnabled = false },
            new() { Enabled = modelEnabled }, factory, db!, null!, null!, NullLogger<LineChatGateway>.Instance);
    }

    private sealed class Model(params string[] responses) : HttpMessageHandler
    {
        public List<(string System, string Data)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var messages = doc.RootElement.GetProperty("messages");
            Requests.Add((messages[0].GetProperty("content").GetString()!, messages[1].GetProperty("content").GetString()!));
            if (Requests.Count > responses.Length) throw new TaskCanceledException("provider private detail");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { message = new { content = responses[Requests.Count - 1] } })
            };
        }
    }
}
