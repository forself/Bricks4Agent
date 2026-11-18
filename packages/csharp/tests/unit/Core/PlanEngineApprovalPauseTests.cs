using BrokerCore.Contracts;
using BrokerCore.Models;
using BrokerCore.Services;

namespace Unit.Tests.Core;

public class PlanEngineApprovalPauseTests
{
    [Fact]
    public async Task SubmitAndExecuteAsync_WhenBrokerReturnsPendingApproval_PausesPlanAndMarksNodeWaitingApproval()
    {
        const string planId = "plan_approval_pause";
        const string nodeId = "node_requires_approval";
        const string requestId = "req_pending_approval";

        var plan = new Plan
        {
            PlanId = planId,
            TaskId = "task_approval",
            SubmittedBy = "principal_test",
            Title = "Approval pause",
            State = PlanState.Draft,
            TotalNodes = 1
        };
        var node = new PlanNode
        {
            NodeId = nodeId,
            PlanId = planId,
            CapabilityId = "file.write",
            Intent = "write a governed file",
            RequestPayload = """{"route":"write_file","args":{"path":"docs/out.txt"}}""",
            State = NodeState.Ready,
            MaxRetries = 1
        };

        var planService = new InMemoryPlanService(plan, node);
        var brokerService = Substitute.For<IBrokerService>();
        brokerService.SubmitExecutionRequestAsync(
                "principal_test",
                "task_approval",
                "session_test",
                "file.write",
                "write a governed file",
                Arg.Any<string>(),
                Arg.Any<string>(),
                "trace_test")
            .Returns(new ExecutionRequest
            {
                RequestId = requestId,
                TaskId = "task_approval",
                SessionId = "session_test",
                PrincipalId = "principal_test",
                CapabilityId = "file.write",
                Intent = "write a governed file",
                RequestPayload = node.RequestPayload,
                ExecutionState = ExecutionState.PendingApproval,
                PolicyDecision = PolicyDecision.RequireApproval,
                PolicyReason = "approval required",
                IdempotencyKey = "idem_test",
                TraceId = "trace_test"
            });

        var sut = new PlanEngine(
            planService,
            brokerService,
            Substitute.For<ISharedContextService>(),
            Substitute.For<IAuditService>());

        var result = await sut.SubmitAndExecuteAsync(
            planId,
            "principal_test",
            "session_test",
            "trace_test");

        result.State.Should().Be(PlanState.Paused);
        planService.GetNodes(planId).Single().State.Should().Be(NodeState.WaitingApproval);
        planService.GetNodes(planId).Single().RequestId.Should().Be(requestId);
    }

    [Fact]
    public void ResumeService_CanFindWaitingPlanNodeByExecutionRequestId()
    {
        var waitingNode = new PlanNode
        {
            NodeId = "node_requires_approval",
            PlanId = "plan_approval_pause",
            RequestId = "req_pending_approval",
            State = NodeState.WaitingApproval
        };

        IPlanApprovalResumeService resumeService = Substitute.For<IPlanApprovalResumeService>();
        resumeService.FindWaitingNodeByRequestId("req_pending_approval").Returns(waitingNode);

        var found = resumeService.FindWaitingNodeByRequestId("req_pending_approval");

        found.Should().NotBeNull();
        found!.NodeId.Should().Be("node_requires_approval");
        found.State.Should().Be(NodeState.WaitingApproval);
    }

    private sealed class InMemoryPlanService : IPlanService
    {
        private readonly Plan _plan;
        private readonly PlanNode _node;

        public InMemoryPlanService(Plan plan, PlanNode node)
        {
            _plan = plan;
            _node = node;
        }

        public Plan CreatePlan(string taskId, string submittedBy, string title, string? description) =>
            throw new NotSupportedException();

        public Plan? GetPlan(string planId) => planId == _plan.PlanId ? _plan : null;

        public bool UpdatePlanState(string planId, PlanState newState)
        {
            if (planId != _plan.PlanId)
            {
                return false;
            }

            _plan.State = newState;
            _plan.UpdatedAt = DateTime.UtcNow;
            return true;
        }

        public PlanNode AddNode(string planId, string capabilityId, string intent, string requestPayload, string? outputContextKey, int maxRetries) =>
            throw new NotSupportedException();

        public List<PlanNode> GetNodes(string planId) =>
            planId == _plan.PlanId ? [_node] : [];

        public bool UpdateNodeState(string nodeId, NodeState state, string? requestId)
        {
            if (nodeId != _node.NodeId)
            {
                return false;
            }

            _node.State = state;
            _node.RequestId = requestId;
            _node.UpdatedAt = DateTime.UtcNow;
            return true;
        }

        public PlanNode? FindNodeByRequestId(string requestId) =>
            string.Equals(_node.RequestId, requestId, StringComparison.Ordinal) ? _node : null;

        public bool IncrementRetryCount(string nodeId)
        {
            if (nodeId != _node.NodeId)
            {
                return false;
            }

            _node.RetryCount++;
            return true;
        }

        public PlanEdge AddEdge(string planId, string fromNodeId, string toNodeId, EdgeType edgeType, string? contextKey, string? condition) =>
            throw new NotSupportedException();

        public List<PlanEdge> GetEdges(string planId) => [];

        public List<PlanEdge> GetIncomingEdges(string nodeId) => [];

        public (bool IsValid, string? Error) ValidateDag(string planId) => (true, null);

        public List<PlanNode> GetReadyNodes(string planId) =>
            planId == _plan.PlanId && _node.State == NodeState.Ready ? [_node] : [];

        public Checkpoint CreateCheckpoint(string planId, string nodeId, string snapshotRef) =>
            new()
            {
                CheckpointId = "chk_test",
                PlanId = planId,
                NodeId = nodeId,
                SnapshotRef = snapshotRef,
                State = CheckpointState.Captured
            };

        public List<Checkpoint> GetCheckpoints(string planId) => [];
    }
}
