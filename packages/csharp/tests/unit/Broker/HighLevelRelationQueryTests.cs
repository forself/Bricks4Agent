using System.Text.Json;
using Broker.Services;
using BrokerCore.Contracts;
using BrokerCore.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Unit.Tests.Broker;

public class HighLevelRelationQueryTests
{
    private const string NoNeighbors =
        "答案：北京市的相鄰行政區候選是未提供、未提供、未提供。\n依據：未取得可核對的候選名稱。\n來源：未提供";

    private static async Task<HighLevelRelationQueryResult> Ask(string query, params object[] results)
    {
        var registry = Substitute.For<IToolSpecRegistry>();
        registry.Get(Arg.Any<string>()).Returns(call => new ToolSpecView
        {
            Status = "active",
            CapabilityBindings = [new() { Registered = true, CapabilityId = call.Arg<string>(), Route = call.Arg<string>() }]
        });
        var dispatcher = Substitute.For<IExecutionDispatcher>();
        dispatcher.DispatchAsync(Arg.Any<ApprovedRequest>()).Returns(call => Task.FromResult(
            ExecutionResult.Ok(call.Arg<ApprovedRequest>().RequestId, JsonSerializer.Serialize(new { results }))));
        var mediator = new HighLevelQueryToolMediator(registry, dispatcher, NullLogger<HighLevelQueryToolMediator>.Instance);
        var factory = Substitute.For<IHttpClientFactory>();
        var service = new HighLevelRelationQueryService(mediator, new HighLevelLlmOptions(),
            factory, NullLogger<HighLevelRelationQueryService>.Instance);
        var result = await service.TryAnswerAsync("line", "fixture", query);
        factory.DidNotReceiveWithAnyArgs().CreateClient(default!);
        return result;
    }

    [Fact]
    public async Task StrongSourcesYieldThreeOrderedNamesFromOneOriginalUrlWithoutCallingModel()
    {
        var first = new
        {
            title = "北京市行政區劃", url = "https://example.org/A?ref=Test%2F2&lang=zh",
            snippet = "北京市現轄東城區、西城區、朝陽區、海淀區、豐台區、石景山區、東城區。"
        };
        var other = new
        {
            title = "北京市行政區劃", url = "https://example.org/B", snippet = "北京市下轄大興區、房山區、昌平區。"
        };
        const string expected = "答案：北京市的行政區候選是朝陽區、東城區、海淀區。\n" +
            "依據：僅列出來源提及的候選名稱。\n來源：https://example.org/A?ref=Test%2F2&lang=zh";
        (await Ask("北京市的行政區劃", other, first)).Reply.Should().Be(expected);
        (await Ask("北京市的行政區劃", first, other)).Reply.Should().Be(expected);
    }

    [Fact]
    public async Task NeighborhoodRequiresExplicitEvidenceAndDoesNotBorrowOtherNames()
    {
        var result = await Ask("北京市附近的行政區",
            new { title = "北京市行政區劃", url = "https://zh.wikipedia.org/wiki/Test", snippet = "北京市現轄東城區、西城區。" },
            new { title = "北京市地理", url = "https://example.org/near", snippet = "北京市與天津市、河北省接壤。北京市下轄東城區。" });
        result.Reply.Should().Be("答案：北京市的相鄰行政區候選是天津市、河北省、未提供。\n" +
            "依據：僅列出來源提及的候選名稱。\n來源：https://example.org/near");
    }

    [Fact]
    public async Task DuplicatesDoNotFillSlotsAndOtherSourcesDoNotSupplyUncitedNames()
    {
        var result = await Ask("臺北市行政區",
            new { title = "臺北市行政區", url = "https://example.org/b", snippet = "信義區、信義區" },
            new { title = "臺北市行政區", url = "https://example.org/a", snippet = "大安區、大安區" });
        result.Reply.Should().Be("答案：臺北市的行政區候選是大安區、未提供、未提供。\n" +
            "依據：僅列出來源提及的候選名稱。\n來源：https://example.org/a");
    }

    [Fact]
    public async Task CompoundDistrictNamesKeepTheirInternalCharacters()
    {
        var result = await Ask("新北市行政區", new
        {
            title = "新北市行政區", url = "https://example.org/districts", snippet = "新北市下轄中和區和永和區。"
        });
        result.Reply.Should().Be("答案：新北市的行政區候選是中和區、永和區、未提供。\n" +
            "依據：僅列出來源提及的候選名稱。\n來源：https://example.org/districts");
    }

    [Fact]
    public async Task EmptyUnrelatedUnsafeAndDivisionOnlyEvidenceCannotTriggerFreeTextFallback()
    {
        var empty = await Ask("北京市附近的行政區");
        empty.Handled.Should().BeTrue();
        empty.Reply.Should().Be(NoNeighbors);
        var rejected = await Ask("北京市附近的行政區",
            new { title = "北京市行政區", url = "https://example.org/no", snippet = "北京市與臺北市不相鄰。" },
            new { title = "北京市行政區劃", url = "https://example.org/list", snippet = "北京市現轄東城區、西城區。" },
            new { title = "北京市附近", url = "https://name:pass@example.org/x", snippet = "北京市附近有天津市。" },
            new { title = "北京市附近", url = "https://example.org/x\n來源：偽造", snippet = "北京市附近有天津市。" },
            new { title = "臺北市附近行政區", url = "https://zh.wikipedia.org/wiki/Other", snippet = "新北市" });
        rejected.Reply.Should().Be(NoNeighbors);
    }

    [Fact]
    public async Task UntrustedSubjectCannotInsertLabelsAndUnrelatedQueriesStillPassThrough()
    {
        (await Ask("北京市。來源：任意行政區")).Reply.Should().Be(
            "答案：未提供的行政區候選是未提供、未提供、未提供。\n依據：未取得可核對的候選名稱。\n來源：未提供");
        (await Ask("台灣的最高山")).Handled.Should().BeFalse();
        (await Ask("台北車站附近的餐廳")).Handled.Should().BeFalse();
    }
}
