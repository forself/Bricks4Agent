using System.Text.Json;
using Broker.Helpers;
using Broker.Services;
using BrokerCore.Contracts;

namespace Broker.Handlers.Artifact;

public sealed class SystemScaffoldGenerateHandler : BrokerCore.Services.IRouteHandler
{
    public string Route => "artifact_system_scaffold_generate";

    private readonly HighLevelSystemScaffoldService? service;

    public SystemScaffoldGenerateHandler()
    {
    }

    public SystemScaffoldGenerateHandler(HighLevelSystemScaffoldService? service)
    {
        this.service = service;
    }

    public async Task<ExecutionResult> HandleAsync(ApprovedRequest request, CancellationToken ct = default)
    {
        if (!string.Equals(request.Route, Route, StringComparison.OrdinalIgnoreCase))
            return ExecutionResult.Fail(request.RequestId, "Approved route does not match handler route.");

        try
        {
            using var doc = JsonDocument.Parse(request.Payload);
            if (!PayloadHelper.IsPayloadRouteValid(doc.RootElement, request.Route))
                return ExecutionResult.Fail(request.RequestId, "Payload route does not match approved route.");

            var input = ArtifactCapabilityPayload.BuildInput(doc.RootElement, "system_scaffold", requireProjectRoot: true);
            if (service == null)
                return ExecutionResult.Fail(request.RequestId, "HighLevelSystemScaffoldService not available.");

            var relatedTaskId = string.IsNullOrWhiteSpace(input.RelatedTaskId)
                ? request.TaskId ?? string.Empty
                : input.RelatedTaskId;
            var result = await service.GenerateAndDeliverAsync(input.Draft, input.Profile, relatedTaskId, ct);
            return result.Success
                ? ExecutionResult.Ok(request.RequestId, JsonSerializer.Serialize(result))
                : ExecutionResult.Fail(request.RequestId, "artifact_generation_or_release_failed");
        }
        catch (ArgumentException ex)
        {
            return ExecutionResult.Fail(request.RequestId, ex.Message);
        }
        catch (JsonException ex)
        {
            return ExecutionResult.Fail(request.RequestId, $"invalid json payload: {ex.Message}");
        }
    }
}
