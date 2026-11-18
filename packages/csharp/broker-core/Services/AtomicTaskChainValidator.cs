using System.Text.Json;

namespace BrokerCore.Services;

public sealed class AtomicTaskChainValidator : IAtomicTaskChainValidator
{
    private static readonly Dictionary<string, (string Behavior, string Subject, string Object, string CapabilityId, string Route)> Whitelist =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["doc_gen"] = ("generate", "document", "draft", "artifact.document.generate", "artifact_document_generate"),
            ["code_gen"] = ("generate", "code", "deliverable", "artifact.code.generate", "artifact_code_generate"),
            ["system_scaffold"] = ("scaffold", "system", "project", "artifact.system_scaffold.generate", "artifact_system_scaffold_generate"),
            ["site_rebuild"] = ("rebuild", "site", "package", "artifact.site_rebuild.generate", "artifact_site_rebuild_generate")
        };

    public AtomicTaskChainValidationResult Validate(AtomicTaskChainDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);

        var result = new AtomicTaskChainValidationResult();

        ValidateWhitelist(draft, result);
        ValidateScope(draft, result);
        ValidateSteps(draft, result);
        ValidateGraph(draft, result);

        return result;
    }

    private static void ValidateWhitelist(AtomicTaskChainDraft draft, AtomicTaskChainValidationResult result)
    {
        if (!Whitelist.TryGetValue(draft.TaskType, out var expected))
        {
            result.Errors.Add($"Task type '{draft.TaskType}' is not in the atomic intent whitelist.");
            return;
        }

        if (!string.Equals(draft.Template.Behavior, expected.Behavior, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(draft.Template.Subject, expected.Subject, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(draft.Template.Object, expected.Object, StringComparison.OrdinalIgnoreCase))
        {
            result.Errors.Add($"Behavior/subject/object for '{draft.TaskType}' is not in the atomic intent whitelist.");
        }

        if (!string.Equals(draft.Template.Capability?.CapabilityId, expected.CapabilityId, StringComparison.OrdinalIgnoreCase))
        {
            result.Errors.Add($"Capability id for '{draft.TaskType}' must be '{expected.CapabilityId}'.");
        }

        if (!string.Equals(draft.Template.Capability?.Route, expected.Route, StringComparison.OrdinalIgnoreCase))
        {
            result.Errors.Add($"Capability route for '{draft.TaskType}' must be '{expected.Route}'.");
        }
    }

    private static void ValidateScope(AtomicTaskChainDraft draft, AtomicTaskChainValidationResult result)
    {
        if (draft.Scope is null || string.IsNullOrWhiteSpace(draft.Scope.Root))
            result.Errors.Add("Atomic task chain scope root is required.");
    }

    private static void ValidateSteps(AtomicTaskChainDraft draft, AtomicTaskChainValidationResult result)
    {
        Whitelist.TryGetValue(draft.TaskType, out var expected);

        foreach (var step in draft.AtomicSteps)
        {
            if (expected != default &&
                (!string.Equals(step.Behavior, expected.Behavior, StringComparison.OrdinalIgnoreCase) ||
                 !string.Equals(step.Subject, expected.Subject, StringComparison.OrdinalIgnoreCase) ||
                 !string.Equals(step.Object, expected.Object, StringComparison.OrdinalIgnoreCase)))
            {
                result.Errors.Add($"Atomic step '{step.StepId}' behavior/subject/object is not in the atomic intent whitelist.");
            }

            if (step.Capability is null ||
                string.IsNullOrWhiteSpace(step.Capability.CapabilityId) ||
                string.IsNullOrWhiteSpace(step.Capability.Route))
            {
                result.Errors.Add($"Atomic step '{step.StepId}' is missing capability.");
                continue;
            }

            if (expected != default &&
                !string.Equals(step.Capability.CapabilityId, expected.CapabilityId, StringComparison.OrdinalIgnoreCase))
            {
                result.Errors.Add($"Atomic step '{step.StepId}' capability id must be '{expected.CapabilityId}'.");
            }

            if (expected != default &&
                !string.Equals(step.Capability.Route, expected.Route, StringComparison.OrdinalIgnoreCase))
            {
                result.Errors.Add($"Atomic step '{step.StepId}' capability route must be '{expected.Route}'.");
            }

            if (!string.Equals(step.PayloadRoute, step.Capability.Route, StringComparison.OrdinalIgnoreCase))
                result.Errors.Add($"Atomic step '{step.StepId}' payload route does not match capability route.");

            var payloadRoute = TryReadPayloadString(step.Payload, "route");
            if (!string.Equals(payloadRoute, step.Capability.Route, StringComparison.OrdinalIgnoreCase))
            {
                result.Errors.Add($"Atomic step '{step.StepId}' payload route must equal capability route.");
            }

            var payloadToolName = TryReadPayloadString(step.Payload, "tool_name");
            if (!string.IsNullOrWhiteSpace(payloadToolName) &&
                !string.Equals(payloadToolName, step.Capability.Route, StringComparison.OrdinalIgnoreCase))
            {
                result.Errors.Add($"Atomic step '{step.StepId}' payload tool_name must equal capability route.");
            }
        }

        foreach (var node in draft.PlanNodes)
        {
            var step = draft.AtomicSteps.FirstOrDefault(candidate => candidate.StepId == node.NodeId);
            if (step is null)
                continue;

            if (!string.Equals(node.CapabilityId, step.Capability?.CapabilityId, StringComparison.OrdinalIgnoreCase))
                result.Errors.Add($"Plan node '{node.NodeId}' capability does not match atomic step capability.");

            if (!string.Equals(node.RequestPayload, step.Payload, StringComparison.Ordinal))
                result.Errors.Add($"Plan node '{node.NodeId}' payload does not match atomic step payload.");
        }
    }

    private static void ValidateGraph(AtomicTaskChainDraft draft, AtomicTaskChainValidationResult result)
    {
        var nodeIds = draft.PlanNodes.Select(node => node.NodeId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var adjacency = nodeIds.ToDictionary(nodeId => nodeId, _ => new List<string>(), StringComparer.OrdinalIgnoreCase);

        foreach (var edge in draft.PlanEdges)
        {
            if (!nodeIds.Contains(edge.FromNodeId) || !nodeIds.Contains(edge.ToNodeId))
            {
                result.Errors.Add($"Plan edge '{edge.EdgeId}' references a missing node.");
                continue;
            }

            adjacency[edge.FromNodeId].Add(edge.ToNodeId);
        }

        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var nodeId in nodeIds)
        {
            if (HasCycle(nodeId, adjacency, visiting, visited))
            {
                result.Errors.Add("Atomic task chain has cyclic dependencies.");
                return;
            }
        }
    }

    private static bool HasCycle(
        string nodeId,
        Dictionary<string, List<string>> adjacency,
        HashSet<string> visiting,
        HashSet<string> visited)
    {
        if (visited.Contains(nodeId))
            return false;

        if (!visiting.Add(nodeId))
            return true;

        foreach (var next in adjacency[nodeId])
        {
            if (HasCycle(next, adjacency, visiting, visited))
                return true;
        }

        visiting.Remove(nodeId);
        visited.Add(nodeId);
        return false;
    }

    private static string? TryReadPayloadString(string payload, string propertyName)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
            return document.RootElement.TryGetProperty(propertyName, out var property) ? property.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
