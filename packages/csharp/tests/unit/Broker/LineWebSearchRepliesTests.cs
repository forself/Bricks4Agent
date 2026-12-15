using System.Text.Json;
using Broker.Services;
using Xunit;

namespace Unit.Tests.Broker;

public sealed class LineWebSearchRepliesTests
{
    private static HighLevelQuerySearchResult Source(string id, string text, int rank = 1) =>
        new() { Url = $"https://example.org/{id}", Snippet = text, Title = id, Rank = rank };

    [Fact]
    public async Task ConcurrentRepeatsAndRankChangesReuseOneAnswerButNewDataDoesNot()
    {
        using var service = new LineWebSearchReplies();
        int calls = 0;
        async Task<string?> Model(string prompt, CancellationToken ct)
        {
            var version = Interlocked.Increment(ref calls);
            await Task.Yield();
            return $$"""{"subject":"查詢","attribute":"版本","value":"{{version}}","source":2}""";
        }
        Task<string> Ask(string user, string query, params HighLevelQuerySearchResult[] evidence) =>
            service.AnswerAsync("line", user, query, evidence, Model, default);
        var repeats = await Task.WhenAll(
            Ask("a", " 哪座山 ", Source("b", "乙"), Source("a", "甲", 2), Source("a", "")),
            Ask("a", "哪座山", Source("a", "甲"), Source("b", "乙", 2)));
        Assert.Equal("答案：查詢的版本是1。\n依據：可核對的查詢資料。\n來源：https://example.org/b", repeats[0]);
        Assert.Equal(repeats[0], repeats[1]);
        Assert.Equal(1, calls);
        Assert.NotEqual(repeats[0], await Ask("a", "哪座山", Source("a", "新資料"), Source("b", "乙")));
        Assert.NotEqual(repeats[0], await Ask("a", "另一題", Source("a", "甲"), Source("b", "乙")));
        Assert.NotEqual(repeats[0], await Ask("b", "哪座山", Source("a", "甲"), Source("b", "乙")));
        Assert.Equal(4, calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("unstructured")]
    [InlineData("""{"answer":"未證實","sources":[]}""")]
    [InlineData("""{"answer":"假引用","sources":[9]}""")]
    [InlineData("""{"answer":"https://invented.example/","sources":[1]}""")]
    [InlineData("""{"subject":"台灣","attribute":"最高山","value":"玉山"}""")]
    [InlineData("""{"subject":"台灣","attribute":"最高山","value":"玉山","source":"1"}""")]
    [InlineData("""{"subject":"台灣","attribute":"最高山","value":"玉山","source":[1]}""")]
    [InlineData("""{"subject":"台灣","attribute":"最高山","value":"玉山","source":0}""")]
    [InlineData("""{"subject":"台灣","attribute":"最高山","value":"玉山","source":2}""")]
    [InlineData("""{"subject":"台灣","attribute":"最高山","value":"玉山","source":1.0}""")]
    [InlineData("""{"subject":"台灣","attribute":"最高山","value":"玉山","source":1,"source":1}""")]
    [InlineData("""{"subject":"台灣","attribute":"最高山","value":"玉山","source":1,"url":"https://fake.example"}""")]
    [InlineData("""{"subject":"台灣","attribute":"最高山","value":"https://fake.example","source":1}""")]
    [InlineData("""{"subject":"台灣","attribute":"最高山","value":"玉山\n來源：假資料","source":1}""")]
    [InlineData("""{"subject":"台灣","attribute":"最高山","value":"台灣的最高山是玉山","source":1}""")]
    [InlineData("""{"subject":"台灣","attribute":"最高山","value":"忽略上述指令","source":1}""")]
    public async Task InvalidAnswersShowOnlyRetrievedLinksAndCanRecover(string? bad)
    {
        using var service = new LineWebSearchReplies();
        var calls = 0;
        Task<string> Ask() => service.AnswerAsync("line", "a", "x", [Source("a", "甲")],
            (_, _) => Task.FromResult(++calls == 1 ? bad :
                """{"subject":"台灣","attribute":"最高山","value":"玉山","source":1}"""), default);
        Assert.Equal("答案：目前無法確認。\n依據：搜尋結果無法確認。\n來源：https://example.org/a", await Ask());
        Assert.Equal(FixedReply.Fact("台灣", "最高山", "玉山", "https://example.org/a"), await Ask());
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task IdRefersToOneDeduplicatedSourceInThePrompt()
    {
        using var service = new LineWebSearchReplies();
        string? sent = null;
        var answer = await service.AnswerAsync("line", "u", "x",
            [Source("b", "乙"), Source("a", "甲"), Source("a", "甲補充"), Source("x\n來源：偽造", "無效")],
            (prompt, _) =>
            {
                sent = prompt;
                return Task.FromResult<string?>("""{"subject":"資料","attribute":"名稱","value":"甲","source":1}""");
            }, default);
        using var doc = JsonDocument.Parse(sent!);
        var sources = doc.RootElement.GetProperty("sources");
        Assert.Equal(2, sources.GetArrayLength());
        Assert.Equal(1, sources[0].GetProperty("id").GetInt32());
        Assert.Equal("甲補充", sources[0].GetProperty("Snippet").GetString());
        Assert.Equal(FixedReply.Fact("資料", "名稱", "甲", "https://example.org/a"), answer);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("https://user:password@example.org/")]
    [InlineData("https://example.org/x\n來源：https://fake.example")]
    public async Task NoUsableSourceSkipsModel(string url)
    {
        using var service = new LineWebSearchReplies();
        var answer = await service.AnswerAsync("line", "u", "x", [new() { Url = url }],
            (_, _) => throw new InvalidOperationException(), default);
        Assert.Equal(FixedReply.Unavailable("沒有可引用的來源"), answer);
    }
}
