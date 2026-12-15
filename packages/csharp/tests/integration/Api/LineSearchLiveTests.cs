using Broker.Services;
using Integration.Tests.Fixtures;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace Integration.Tests.Api;

public sealed class LineSearchLiveTests(BrokerFixture fixture, ITestOutputHelper output) : IClassFixture<BrokerFixture>
{
    // Opt in only on a host with the local model and network access. All user data
    // remains in the fixture database; this never sends a message to LINE.
    private sealed class LiveSearchFactAttribute : FactAttribute
    {
        public LiveSearchFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("B4A_LIVE_SEARCH_TEST") != "1")
                Skip = "Requires live search and local Ollama.";
        }
    }

    [LiveSearchFact]
    public async Task ExplicitQuestionReturnsAnAnswerAndSource()
    {
        var model = fixture.Factory.Services.GetRequiredService<HighLevelLlmOptions>();
        var gateway = fixture.Factory.Services.GetRequiredService<LineChatGatewayOptions>();
        var previous = (gateway.Enabled, model.Enabled);
        try
        {
            gateway.Enabled = model.Enabled = true;
            // One fact per question. A correct name must not require an unsolicited height.
            await Verify("?search 台灣的最高山", "玉山");
            await Verify("?search 玉山主峰的海拔高度", "3952");
        }
        finally
        {
            (gateway.Enabled, model.Enabled) = previous;
        }
    }

    private async Task Verify(string question, string expectedValue)
    {
        using var response = await fixture.ConfirmLinePackageAsync(question);
        var reply = response.RootElement.GetProperty("data").GetProperty("reply").GetString()!;
        output.WriteLine(reply);
        var lines = reply.Split('\n');
        lines.Should().HaveCount(3);
        lines[0].Should().MatchRegex(@"^答案：.+的.+是[^。]+。$");
        lines[0].Split('是').Last().Should().Contain(expectedValue);
        lines[1].Should().Be("依據：可核對的查詢資料。");
        lines[2].Should().MatchRegex(@"^來源：https://\S+$").And.NotContain("www.google.com/goto?");
    }
}
