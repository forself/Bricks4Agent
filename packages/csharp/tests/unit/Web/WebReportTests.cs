using System.Text.Json;
using Broker.Services;
using BrokerCore.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Unit.Tests.Web;

public class WebReportComposerTests
{
    private static readonly WebReportSource[] Sources =
    [
        new("台鐵時刻表改點", "https://example.com/a", "snippet A", "台鐵調整發車時間。"),
        new("高鐵增班", "https://example.com/b", "snippet B", "高鐵週六增開兩班列車。"),
    ];

    private const string Valid = """{"source":2,"keyword":"高鐵","excerpt":"高鐵週六增開兩班列車"}""";
    private const string Empty = """{"source":0,"keyword":"未提供","excerpt":"未提供"}""";
    private const string Blank = "關鍵詞：未提供。依據：「未提供」。來源：未提供。";

    private static string Slots(string first, string second = Empty, string third = Empty)
        => "{\"items\":[" + first + "," + second + "," + third + "]}";

    [Fact]
    public void PromptRequestsOnlyClosedJsonAndRetainsSourceNumbers()
    {
        var prompt = WebReportComposer.BuildSynthesisPrompt("台灣鐵路改點", Sources);
        prompt.Should().Contain("台灣鐵路改點").And.Contain("JSON").And.Contain("\"items\"");
        prompt.Should().Contain("[1] 台鐵時刻表改點 https://example.com/a").And.Contain("台鐵調整發車時間");
        prompt.Should().Contain("[2] 高鐵增班 https://example.com/b").And.Contain("高鐵週六增開兩班列車");
        prompt.Should().NotContain("snippet A").And.NotContain("snippet B");
    }

    [Fact]
    public void ReportIsGeneratedWithThreeOrderedExtractsAndTenStableReferenceSlots()
    {
        var report = WebReportComposer.Compose("台灣鐵路改點",
            Slots(Valid, """{"source":1,"keyword":"發車","excerpt":"台鐵調整發車時間"}"""), Sources);
        report.Should().Be("# 台灣鐵路改點 研究報告\n\n狀態：已核對引用摘錄。\n\n## 查詢重點\n\n" +
            "1. 關鍵詞：高鐵。依據：「高鐵週六增開兩班列車」。來源：[2]。\n" +
            "2. 關鍵詞：發車。依據：「台鐵調整發車時間」。來源：[1]。\n" +
            $"3. {Blank}\n\n## 參考來源\n\n" +
            "1. 名稱：台鐵時刻表改點。網址：<https://example.com/a>\n" +
            "2. 名稱：高鐵增班。網址：<https://example.com/b>\n" +
            string.Concat(Enumerable.Range(3, 8).Select(i => $"{i}. 名稱：未提供。網址：未提供\n")));
    }

    [Fact]
    public void RejectsProseOpenSchemasDuplicateKeysWrongCountsAndTypes()
    {
        var good = Slots(Valid);
        string?[] rejected =
        [
            null, "", "## 摘要\n不可信文章 [1]", "前言" + good, good + "後記", good + good,
            "[null]", "{}", "null", "{", "{\"items\":[" + Valid + "]}",
            good.Replace("]}", "," + Empty + "]}"), good.Replace("\"items\"", "\"Items\""),
            good.Replace("\"items\"", "\"items\":[],\"items\""),
            good.Replace("\"items\"", "\"summary\":\"文章\",\"items\""),
            good.Replace("\"source\":2", "\"source\":1,\"source\":2"),
            good.Replace("\"source\":2", "\"extra\":1,\"source\":2"),
            good.Replace("\"source\":2", "\"source\":\"2\""),
            Slots(Valid, "null"), Slots(Valid, "{}"), Slots(Valid, Empty.Replace("\"keyword\":\"未提供\"", "\"keyword\":null")),
            good.Replace("\"source\":2", "\"source\":2.0"), good.Replace("\"source\":2", "\"source\":2/*comment*/"),
            good.Replace("\"excerpt\":\"高鐵週六增開兩班列車\"", "\"excerpt\":\"\\uD800\""),
            Slots(Valid, Empty.Replace("\"source\":0", "\"source\":1").Replace("未提供", new string('x', 4096)))
        ];
        var blank = WebReportComposer.Compose("主題", null, Sources);
        blank.Should().Contain("未取得可核對的摘錄").And.Contain(Blank, Exactly.Thrice());
        blank.Should().NotContain("台鐵調整發車時間").And.NotContain("snippet A");
        foreach (var body in rejected)
            WebReportComposer.Compose("主題", body, Sources).Should().Be(blank, "the schema must reject {0}", body);
    }

    [Fact]
    public void WrongSourceAndUnsupportedKeywordAreBlankWithoutShiftingVerifiedRows()
    {
        var report = WebReportComposer.Compose("主題", Slots(
            Valid.Replace(":2", ":1"), Valid, Valid.Replace("\"高鐵\"", "\"發車\"")), Sources);
        report.Should().Contain($"1. {Blank}\n2. 關鍵詞：高鐵。依據：「高鐵週六增開兩班列車」。來源：[2]。\n3. {Blank}");
    }

    [Fact]
    public void NoOutOfRangeInventedTruncatedDuplicateOrHiddenSnippetEvidence()
    {
        var sources = Sources.Append(new WebReportSource("C", "https://example.com/c", "摘要",
            new string('字', WebReportComposer.DefaultExcerptLength) + "截斷內容")).ToArray();
        var report = WebReportComposer.Compose("主題", Slots(Valid.Replace(":2", ":4"),
            """{"source":3,"keyword":"截斷","excerpt":"截斷內容"}""",
            """{"source":1,"keyword":"snippet","excerpt":"snippet A"}"""), sources);
        report.Should().Be(WebReportComposer.Compose("主題", null, sources));
        WebReportComposer.Compose("主題", Slots(Valid, Valid,
            """{"source":1,"keyword":"假","excerpt":"假資料"}"""), sources)
            .Should().Contain($"2. {Blank}\n3. {Blank}");
    }

    [Fact]
    public void InvalidLinksTitlesAndTopicCannotInjectMarkdownOrRenumberCitations()
    {
        WebReportSource[] sources =
        [
            new("惡意", "javascript:alert(1)", "高鐵週六增開兩班列車"),
            Sources[1] with { Title = "名稱\n## 竄改", Url = "https://example.com/B(2)?q=Two%20Words&lang=zh" },
            new("連結", "https://host/x\n## 新增章節", "資料"),
            new("帳密", "https://user:secret@host/path", "資料"),
            new("", "https://example.com/z", "資料")
        ];
        var report = WebReportComposer.Compose("主題\n# 注入", Slots(Valid.Replace(":2", ":1"), Valid), sources);
        report.Should().StartWith("# 未提供 研究報告\n").And.Contain($"1. {Blank}\n");
        report.Should().Contain("2. 關鍵詞：高鐵。依據：「高鐵週六增開兩班列車」。來源：[2]。");
        report.Should().Contain("2. 名稱：未提供。網址：<https://example.com/B(2)?q=Two%20Words&lang=zh>");
        report.Should().Contain("5. 名稱：未提供。網址：<https://example.com/z>");
        report.Should().NotContain("竄改").And.NotContain("javascript").And.NotContain("secret").And.NotContain("新增章節");
        var prompt = WebReportComposer.BuildSynthesisPrompt("主題", sources);
        prompt.Should().NotContain("javascript").And.NotContain("secret").And.Contain("[2] 未提供 https://example.com/B");
    }

    [Fact]
    public void EvenVerbatimContentMustFitTheSharedSlotRules()
    {
        foreach (var text in new[] { "原文\n來源：偽造", "原文。補寫", "原文[1]", "原文\u2028標籤", "原文" + new string('字', 99) })
        {
            var item = JsonSerializer.Serialize(new { source = 1, keyword = "原文", excerpt = text });
            var source = new WebReportSource("標題", "https://example.com", text);
            WebReportComposer.Compose("主題", Slots(item), [source]).Should().Contain(Blank, Exactly.Thrice());
        }
    }
}

public class WebReportSynthesisServiceTests
{
    private const string Extracts = """
        {"items":[
          {"source":1,"keyword":"台鐵","excerpt":"台鐵調整發車時間"},
          {"source":2,"keyword":"高鐵","excerpt":"高鐵週六增開兩班列車"},
          {"source":0,"keyword":"未提供","excerpt":"未提供"}
        ]}
        """;

    private sealed class FakeContentProvider : IWebContentProvider
    {
        public List<WebReportSource> Hits { get; init; } = new();
        public Func<string, string>? Fetch { get; init; }
        public bool ThrowOnFetch { get; init; }

        public Task<IReadOnlyList<WebReportSource>> SearchAsync(string topic, int maxSources, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<WebReportSource>>(Hits);

        public Task<string> FetchAsync(string url, int maxLength, CancellationToken ct)
        {
            if (ThrowOnFetch)
            {
                throw new HttpRequestException("boom");
            }

            return Task.FromResult(Fetch?.Invoke(url) ?? $"content::{url}");
        }
    }

    private sealed class FakeLlm : IWebReportLlm
    {
        public string? Body { get; init; }
        public bool Throw { get; init; }
        public string? LastPrompt { get; private set; }

        public Task<string?> SynthesizeAsync(string prompt, CancellationToken ct)
        {
            LastPrompt = prompt;
            if (Throw) throw new HttpRequestException("provider unavailable");
            return Task.FromResult(Body);
        }
    }

    private static WebReportSynthesisService Build(IWebContentProvider content, IWebReportLlm llm)
        => new(content, llm, NullLogger<WebReportSynthesisService>.Instance);

    [Theory]
    [InlineData(Extracts, true, false, true)]
    [InlineData(Extracts, false, false, false)]
    [InlineData(Extracts, true, true, false)]
    [InlineData("## 自由文章", true, false, false)]
    public async Task ProxyOnlyReturnsCompletedClosedJsonWithoutToolCalls(
        string body, bool done, bool calls, bool accept)
    {
        var llm = Substitute.For<ILlmProxyService>();
        llm.IsEnabled.Returns(true);
        llm.BuildRuntimeSpec().Returns(new AgentRuntimeSpec());
        var response = new LlmChatResult { Content = body, Done = done };
        if (calls) response.ToolCalls.Add("untrusted");
        llm.ChatAsync(Arg.Any<JsonElement>(), null, Arg.Any<CancellationToken>()).Returns(response);
        var provider = new LlmProxyReportLlm(llm, NullLogger<LlmProxyReportLlm>.Instance);
        (await provider.SynthesizeAsync("主題", default)).Should().Be(accept ? body : null);
    }

    [Fact]
    public async Task UnsafeUrlsAreNotFetchedAndMetadataOrderDoesNotChange()
    {
        var fetched = new List<string>();
        var content = new FakeContentProvider
        {
            Hits =
            {
                new("未核實", "https://user:secret@example.org/1", "台鐵調整發車時間"),
                new("高鐵增班", "https://example.org/2", "摘要")
            },
            Fetch = url => { fetched.Add(url); return "高鐵週六增開兩班列車"; }
        };
        var result = await Build(content, new FakeLlm { Body = Extracts }).GenerateReportAsync("交通");
        fetched.Should().Equal("https://example.org/2");
        result.Sources.Select(s => s.Url).Should().Equal(content.Hits.Select(h => h.Url));
        result.Markdown.Should().NotContain("secret").And.NotContain("台鐵調整發車時間");
        result.Markdown.Should().Contain("2. 關鍵詞：高鐵。依據：「高鐵週六增開兩班列車」。來源：[2]。");
    }

    [Fact]
    public async Task GenerateReportAsync_synthesizes_report_with_all_sources()
    {
        var content = new FakeContentProvider
        {
            Hits =
            {
                new("A", "https://example.com/a", "sa"),
                new("B", "https://example.com/b", "sb"),
                new("C", "https://example.com/c", "sc"),
            },
            Fetch = url => url.EndsWith("/a") ? "台鐵調整發車時間。" : "高鐵週六增開兩班列車。",
        };
        var llm = new FakeLlm { Body = Extracts };
        var service = Build(content, llm);

        var result = await service.GenerateReportAsync("交通新聞");

        result.LlmSucceeded.Should().BeTrue();
        result.Sources.Should().HaveCount(3);
        result.Sources[0].Content.Should().Be("台鐵調整發車時間。");
        result.Markdown.Should().Contain("1. 關鍵詞：台鐵。依據：「台鐵調整發車時間」。來源：[1]。");
        result.Markdown.Should().Contain("2. 關鍵詞：高鐵。依據：「高鐵週六增開兩班列車」。來源：[2]。");
        result.Markdown.Should().Contain("https://example.com/a");
        result.Markdown.Should().Contain("https://example.com/b");
        result.Markdown.Should().Contain("https://example.com/c");
        result.FileName.Should().Be("交通新聞-report.md");
        llm.LastPrompt.Should().Contain("台鐵調整發車時間。");
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("## 自由文章\n內容 [1]。", false)]
    [InlineData(Extracts, false)]
    [InlineData(null, true)]
    public async Task NoVerifiedRowsAlwaysProducesSameTemplateAndRetainsRawMetadata(string? body, bool throws)
    {
        var content = new FakeContentProvider
        {
            Hits = { new("A", "https://example.com/a", "sa") },
        };
        var service = Build(content, new FakeLlm { Body = body, Throw = throws });

        var result = await service.GenerateReportAsync("主題");

        result.LlmSucceeded.Should().BeFalse();
        result.Markdown.Should().Be(WebReportComposer.Compose("主題", null, result.Sources));
        result.Markdown.Should().NotContain("content::").And.NotContain("自由文章");
        result.Sources.Single().Content.Should().Be("content::https://example.com/a");
        result.Markdown.Should().Contain("https://example.com/a");
    }

    [Fact]
    public async Task GenerateReportAsync_returns_helpful_message_when_no_sources()
    {
        var service = Build(new FakeContentProvider(), new FakeLlm { Body = "x" });

        var result = await service.GenerateReportAsync("冷門主題");

        result.Sources.Should().BeEmpty();
        result.LlmSucceeded.Should().BeFalse();
        result.Markdown.Should().Contain("找不到相關的網路來源");
        result.Markdown.Should().Be(WebReportComposer.Compose("冷門主題", null, []));
    }

    [Fact]
    public async Task GenerateReportAsync_rejects_empty_topic()
    {
        var service = Build(new FakeContentProvider(), new FakeLlm { Body = "x" });

        var result = await service.GenerateReportAsync("   ");

        result.Markdown.Should().Contain("請提供查詢主題");
        result.Markdown.Should().Be(WebReportComposer.Compose("", null, []));
        result.FileName.Should().Be("report.md");
    }

    [Fact]
    public async Task GenerateReportAsync_survives_fetch_failures()
    {
        var content = new FakeContentProvider
        {
            Hits = { new("A", "https://example.com/a", "台鐵調整發車時間。") },
            ThrowOnFetch = true,
        };
        var service = Build(content, new FakeLlm { Body = Extracts });

        var result = await service.GenerateReportAsync("主題");

        result.Sources.Should().HaveCount(1);
        result.Sources[0].Content.Should().BeEmpty();
        result.LlmSucceeded.Should().BeTrue();
        result.Markdown.Should().Contain("1. 關鍵詞：台鐵。依據：「台鐵調整發車時間」。來源：[1]。");
        result.Markdown.Should().NotContain("高鐵");
        result.Markdown.Should().Contain("https://example.com/a");
    }
}
