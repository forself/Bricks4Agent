using System.Text.Json;
using BrokerCore.Models;

namespace BrokerCore.Services;

public sealed class AtomicTaskChainMaterializer : IAtomicTaskChainMaterializer
{
    private readonly IAtomicTaskChainStore _chainStore;
    private readonly IBrokerService _brokerService;
    private readonly IAtomicExecutionSessionService _sessionService;
    private readonly IPlanService _planService;

    public AtomicTaskChainMaterializer(
        IAtomicTaskChainStore chainStore,
        IBrokerService brokerService,
        IAtomicExecutionSessionService sessionService,
        IPlanService planService)
    {
        _chainStore = chainStore;
        _brokerService = brokerService;
        _sessionService = sessionService;
        _planService = planService;
    }

    public AtomicTaskChainMaterializationResult Materialize(string chainId, AtomicTaskChainDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);

        var chain = _chainStore.GetChain(chainId);
        if (chain == null)
        {
            return Failed($"Atomic task chain '{chainId}' was not found.");
        }

        if (chain.State != AtomicTaskChainState.Preverified)
        {
            return Failed($"Atomic task chain '{chainId}' is not preverified.");
        }

        try
        {
            var scopeDescriptor = JsonSerializer.Serialize(new
            {
                workspace_root = draft.Scope.Root,
                source_channel = draft.Scope.Channel,
                source_user_id = draft.Scope.UserId,
                chain_id = chainId
            });

            var task = _brokerService.CreateTask(
                draft.PrincipalId,
                draft.TaskType,
                scopeDescriptor,
                assignedPrincipalId: draft.PrincipalId,
                assignedRoleId: "atomic-executor");

            var session = _sessionService.CreateSession(new AtomicExecutionSessionRequest
            {
                TaskId = task.TaskId,
                PrincipalId = draft.PrincipalId,
                Scope = draft.Scope,
                CapabilityIds = draft.PlanNodes.Select(node => node.CapabilityId).ToArray()
            });

            var plan = _planService.CreatePlan(
                task.TaskId,
                draft.PrincipalId,
                string.IsNullOrWhiteSpace(draft.Template.Proposition) ? draft.TaskType : draft.Template.Proposition,
                description: $"Atomic chain {chainId}");

            var nodeIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var nodeDraft in draft.PlanNodes.OrderBy(node => node.Ordinal))
            {
                var node = _planService.AddNode(
                    plan.PlanId,
                    nodeDraft.CapabilityId,
                    nodeDraft.Intent,
                    nodeDraft.RequestPayload,
                    nodeDraft.OutputContextKey,
                    nodeDraft.MaxRetries);
                nodeIds[nodeDraft.NodeId] = node.NodeId;
            }

            foreach (var edgeDraft in draft.PlanEdges)
            {
                _planService.AddEdge(
                    plan.PlanId,
                    nodeIds[edgeDraft.FromNodeId],
                    nodeIds[edgeDraft.ToNodeId],
                    ToEdgeType(edgeDraft.EdgeType),
                    edgeDraft.ContextKey,
                    edgeDraft.Condition);
            }

            _chainStore.LinkMaterializedIds(chainId, task.TaskId, plan.PlanId, session.Session.SessionId);
            _chainStore.UpdateState(chainId, AtomicTaskChainState.Materialized);

            return new AtomicTaskChainMaterializationResult
            {
                Succeeded = true,
                TaskId = task.TaskId,
                PlanId = plan.PlanId,
                SessionId = session.Session.SessionId
            };
        }
        catch (Exception ex)
        {
            _chainStore.UpdateState(chainId, AtomicTaskChainState.MaterializationFailed);
            return Failed(ex.Message);
        }
    }

    private static AtomicTaskChainMaterializationResult Failed(string error) => new()
    {
        Succeeded = false,
        Error = error
    };

    private static EdgeType ToEdgeType(AtomicPlanEdgeType edgeType) => edgeType switch
    {
        AtomicPlanEdgeType.DataFlow => EdgeType.DataFlow,
        AtomicPlanEdgeType.ApprovalGate => EdgeType.ApprovalGate,
        _ => EdgeType.ControlFlow
    };
}
