using Broker.Services;
using FluentAssertions;
using Integration.Tests.Fixtures;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Integration.Tests.Api;

public class DisabledConversationTests : IClassFixture<BrokerFixture>
{
    private readonly BrokerFixture _fixture;

    public DisabledConversationTests(BrokerFixture fixture) => _fixture = fixture;

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task DisabledGatewayOrModel_ReturnsWithoutCallingExternalServices(bool gatewayEnabled, bool modelEnabled)
    {
        using var scope = _fixture.Factory.Services.CreateScope();
        var gatewayOptions = scope.ServiceProvider.GetRequiredService<LineChatGatewayOptions>();
        var modelOptions = scope.ServiceProvider.GetRequiredService<HighLevelLlmOptions>();
        var previousGateway = gatewayOptions.Enabled;
        var previousModel = modelOptions.Enabled;
        try
        {
            gatewayOptions.Enabled = gatewayEnabled;
            modelOptions.Enabled = modelEnabled;
            var gateway = scope.ServiceProvider.GetRequiredService<LineChatGateway>();
            var result = await gateway.ChatAsync("disabled-conversation-regression", "hello", new CancellationToken(canceled: true));
            result.Error.Should().Be("llm_disabled");
            result.HistoryCount.Should().Be(0);
        }
        finally
        {
            gatewayOptions.Enabled = previousGateway;
            modelOptions.Enabled = previousModel;
        }
    }
}
