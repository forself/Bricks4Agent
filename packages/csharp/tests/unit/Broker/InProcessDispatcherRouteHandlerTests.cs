using Broker.Adapters;
using BrokerCore.Contracts;
using BrokerCore.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Unit.Tests.Broker;

public class InProcessDispatcherRouteHandlerTests
{
    [Fact]
    public async Task DispatchAsync_UsesRegisteredRouteHandlerBeforeFallbackSwitch()
    {
        var handler = new TestRouteHandler("artifact_document_generate");
        var dispatcher = new InProcessDispatcher(
            NullLogger<InProcessDispatcher>.Instance,
            routeHandlers: [handler]);

        var result = await dispatcher.DispatchAsync(new ApprovedRequest
        {
            RequestId = "req_artifact",
            CapabilityId = "artifact.document.generate",
            Route = "artifact_document_generate",
            Payload = """{"route":"artifact_document_generate","args":{}}""",
            Scope = "{}",
            TraceId = "trace_artifact"
        });

        result.Success.Should().BeTrue();
        result.ResultPayload.Should().Contain("handled");
        handler.Calls.Should().Be(1);
    }

    [Fact]
    public void CanHandle_ReturnsTrueForRegisteredRouteHandler()
    {
        var dispatcher = new InProcessDispatcher(
            NullLogger<InProcessDispatcher>.Instance,
            routeHandlers: [new TestRouteHandler("artifact_document_generate")]);

        dispatcher.CanHandle("artifact_document_generate").Should().BeTrue();
    }

    private sealed class TestRouteHandler(string route) : IRouteHandler
    {
        public int Calls { get; private set; }
        public string Route { get; } = route;

        public Task<ExecutionResult> HandleAsync(ApprovedRequest request, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(ExecutionResult.Ok(request.RequestId, """{"handled":true}"""));
        }
    }
}
