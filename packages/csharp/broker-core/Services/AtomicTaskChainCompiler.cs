using System.Text.Json;

namespace BrokerCore.Services;

public sealed class AtomicTaskChainCompiler : IAtomicTaskChainCompiler
{
    private static readonly HashSet<string> SupportedTaskTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "doc_gen",
        "code_gen",
        "system_scaffold",
        "site_rebuild"
    };

    public AtomicTaskChainDraft Compile(AtomicTaskChainCompileRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Template);

        if (!SupportedTaskTypes.Contains(request.Template.TaskType))
            throw new ArgumentException($"Unsupported atomic task type '{request.Template.TaskType}'.", nameof(request));

        var capability = request.Template.Capability ?? new AtomicCapabilityRoute();
        var proposition = string.IsNullOrWhiteSpace(request.Template.Proposition)
            ? $"{request.Template.Behavior} {request.Template.Subject} {request.Template.Object}".Trim()
            : request.Template.Proposition.Trim();

        var stepId = IdGen.New("atstep");
        var args = BuildArgs(request, proposition);
        var payload = JsonSerializer.Serialize(new
        {
            route = capability.Route,
            tool_name = capability.Route,
            task_type = request.Template.TaskType,
            proposition,
            args
        });

        var step = new AtomicTaskStepDefinition
        {
            StepId = stepId,
            Ordinal = 0,
            Proposition = proposition,
            Behavior = request.Template.Behavior,
            Subject = request.Template.Subject,
            Object = request.Template.Object,
            Capability = capability,
            PayloadRoute = capability.Route,
            Payload = payload
        };

        return new AtomicTaskChainDraft
        {
            TaskId = request.TaskId,
            PlanId = request.PlanId,
            SessionId = request.SessionId,
            PrincipalId = request.PrincipalId,
            TraceId = request.TraceId,
            TaskType = request.Template.TaskType,
            Scope = request.Scope,
            Template = request.Template,
            AtomicSteps = [step],
            PlanNodes =
            [
                new AtomicPlanNodeDraft
                {
                    NodeId = stepId,
                    PlanId = request.PlanId,
                    Ordinal = 0,
                    CapabilityId = capability.CapabilityId,
                    Intent = proposition,
                    RequestPayload = payload,
                    OutputContextKey = $"{stepId}:output",
                    MaxRetries = 1
                }
            ],
            PlanEdges = []
        };
    }

    private static Dictionary<string, object?> BuildArgs(
        AtomicTaskChainCompileRequest request,
        string proposition)
    {
        var args = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["root"] = request.Scope.Root,
            ["channel"] = request.Scope.Channel,
            ["user_id"] = request.Scope.UserId,
            ["behavior"] = request.Template.Behavior,
            ["subject"] = request.Template.Subject,
            ["object"] = request.Template.Object,
            ["proposition"] = proposition
        };

        if (string.IsNullOrWhiteSpace(request.ArgsJson))
            return args;

        using var document = JsonDocument.Parse(request.ArgsJson);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Atomic compile args must be a JSON object.", nameof(request));

        foreach (var property in document.RootElement.EnumerateObject())
            args[property.Name] = property.Value.Clone();

        return args;
    }
}
