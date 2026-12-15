using Broker.Services;
using BrokerCore.Contracts;
using BrokerCore.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Unit.Tests.Broker;

public class HighLevelSearchFallbackTests
{
    [Theory]
    [InlineData("hit", "unused", "unused", "web.search.google", 1)]
    [InlineData("empty", "hit", "unused", "web.search.duckduckgo", 2)]
    [InlineData("opaque", "hit", "unused", "web.search.duckduckgo", 2)]
    [InlineData("wrapped", "unused", "unused", "web.search.google", 1)]
    [InlineData("fail", "hit", "unused", "web.search.duckduckgo", 2)]
    [InlineData("empty", "invalid", "hit", "knowledge.wikipedia.search", 3)]
    [InlineData("empty", "empty", "empty", "search_no_evidence", 3)]
    [InlineData("fail", "fail", "fail", "search_unavailable", 3)]
    public async Task StopsAtFirstSourceWithCitableResults(
        string google, string duck, string wiki, string expected, int count)
    {
        var registry = Substitute.For<IToolSpecRegistry>();
        registry.Get(Arg.Any<string>()).Returns(call => new ToolSpecView
        {
            Status = "active",
            CapabilityBindings = [new() { Registered = true, CapabilityId = call.Arg<string>(), Route = call.Arg<string>() }]
        });
        var dispatcher = Substitute.For<IExecutionDispatcher>();
        var responses = new Queue<string>([google, duck, wiki]);
        var calls = new List<string>();
        dispatcher.DispatchAsync(Arg.Any<ApprovedRequest>()).Returns(call =>
        {
            var req = call.Arg<ApprovedRequest>();
            calls.Add(req.CapabilityId);
            var response = responses.Dequeue();
            if (response == "fail") return Task.FromResult(ExecutionResult.Fail(req.RequestId, "unavailable"));
            var items = response switch
            {
                "empty" => "[]",
                "invalid" => """[{},{"title":"Link without URL"}]""",
                "opaque" => """[{"title":"temporary","url":"https://www.google.com/goto?url=opaque&gsessionid=rotating"},{"title":"missing","url":"https://www.google.com/url"}]""",
                "wrapped" => """[{"title":"direct","url":"https://www.google.com/url?q=https%3A%2F%2Fexample.org%2Fmountain"}]""",
                "hit" => """[{"title":"山峰資料","url":"https://example.org/mountain","snippet":"測試摘要"}]""",
                _ => throw new InvalidOperationException("Unexpected dispatch.")
            };
            return Task.FromResult(ExecutionResult.Ok(req.RequestId, "{\"results\":" + items + "}"));
        });
        var mediator = new HighLevelQueryToolMediator(registry, dispatcher, NullLogger<HighLevelQueryToolMediator>.Instance);
        var result = await mediator.SearchWebAsync("line", "fixture", "台灣的最高山", includeWikipedia: true);
        Assert.Equal(new[] { "web.search.google", "web.search.duckduckgo", "knowledge.wikipedia.search" }.Take(count), calls);
        Assert.Equal(expected, result.Success ? result.ToolId : result.Error);
        if (result.Success) Assert.Contains("https://example.org/mountain", result.Reply);
    }
}
