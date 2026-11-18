namespace BrokerCore.Services;

public interface IAtomicTaskChainCompiler
{
    AtomicTaskChainDraft Compile(AtomicTaskChainCompileRequest request);
}

public sealed class AtomicTaskChainCompileRequest
{
    public string TaskId { get; set; } = string.Empty;
    public string PlanId { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty;
    public string PrincipalId { get; set; } = string.Empty;
    public string TraceId { get; set; } = string.Empty;
    public AtomicTaskScope Scope { get; set; } = new();
    public AtomicIntentTemplate Template { get; set; } = new();
    public string ArgsJson { get; set; } = "{}";
}

public sealed class AtomicTaskScope
{
    public string Root { get; set; } = string.Empty;
    public string Channel { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
}

public sealed class AtomicIntentTemplate
{
    public string TaskType { get; set; } = string.Empty;
    public string Behavior { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    public string Object { get; set; } = string.Empty;
    public string Proposition { get; set; } = string.Empty;
    public AtomicCapabilityRoute Capability { get; set; } = new();
}

public sealed class AtomicCapabilityRoute
{
    public string CapabilityId { get; set; } = string.Empty;
    public string Route { get; set; } = string.Empty;
}

public sealed class AtomicTaskChainDraft
{
    public string TaskId { get; set; } = string.Empty;
    public string PlanId { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty;
    public string PrincipalId { get; set; } = string.Empty;
    public string TraceId { get; set; } = string.Empty;
    public string TaskType { get; set; } = string.Empty;
    public AtomicTaskScope Scope { get; set; } = new();
    public AtomicIntentTemplate Template { get; set; } = new();
    public List<AtomicTaskStepDefinition> AtomicSteps { get; set; } = [];
    public List<AtomicPlanNodeDraft> PlanNodes { get; set; } = [];
    public List<AtomicPlanEdgeDraft> PlanEdges { get; set; } = [];
}

public sealed class AtomicTaskStepDefinition
{
    public string StepId { get; set; } = string.Empty;
    public int Ordinal { get; set; }
    public string Proposition { get; set; } = string.Empty;
    public string Behavior { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    public string Object { get; set; } = string.Empty;
    public AtomicCapabilityRoute Capability { get; set; } = new();
    public string PayloadRoute { get; set; } = string.Empty;
    public string Payload { get; set; } = "{}";
    public List<string> DependsOnStepIds { get; set; } = [];
}

public sealed class AtomicPlanNodeDraft
{
    public string NodeId { get; set; } = string.Empty;
    public string PlanId { get; set; } = string.Empty;
    public int Ordinal { get; set; }
    public string CapabilityId { get; set; } = string.Empty;
    public string Intent { get; set; } = string.Empty;
    public string RequestPayload { get; set; } = "{}";
    public string? OutputContextKey { get; set; }
    public int MaxRetries { get; set; } = 1;
}

public sealed class AtomicPlanEdgeDraft
{
    public string EdgeId { get; set; } = string.Empty;
    public string PlanId { get; set; } = string.Empty;
    public string FromNodeId { get; set; } = string.Empty;
    public string ToNodeId { get; set; } = string.Empty;
    public AtomicPlanEdgeType EdgeType { get; set; } = AtomicPlanEdgeType.ControlFlow;
    public string? ContextKey { get; set; }
    public string? Condition { get; set; }
}

public enum AtomicPlanEdgeType
{
    DataFlow = 0,
    ControlFlow = 1,
    ApprovalGate = 2
}
