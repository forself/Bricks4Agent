using BrokerCore.Contracts;
using BrokerCore.Models;
using BrokerCore.Services;

namespace Unit.Tests.Core;

public class AtomicTaskChainMaterializerTests
{
    [Fact]
    public void Materialize_PreverifiedChain_CreatesTaskSessionGrantsPlanNodesEdgesAndLinksChain()
    {
        var store = new RecordingAtomicTaskChainStore(new AtomicTaskChain
        {
            ChainId = "chain_ready",
            SourceDigest = "digest",
            State = AtomicTaskChainState.Preverified
        });
        var broker = new RecordingBrokerService();
        var sessions = new RecordingAtomicExecutionSessionService();
        var plans = new RecordingPlanService();
        var materializer = new AtomicTaskChainMaterializer(store, broker, sessions, plans);
        var draft = DraftWithTwoNodes();

        var result = materializer.Materialize("chain_ready", draft);

        result.Succeeded.Should().BeTrue();
        result.TaskId.Should().Be("task_created");
        result.PlanId.Should().Be("plan_created");
        result.SessionId.Should().Be("ses_created");

        broker.CreatedTasks.Should().ContainSingle(task => task.TaskType == "doc_gen");
        sessions.Requests.Should().ContainSingle();
        sessions.Requests.Single().CapabilityIds.Should().BeEquivalentTo(["cap_a", "cap_b"]);
        plans.CreatedPlans.Should().ContainSingle(plan => plan.TaskId == "task_created");
        plans.Nodes.Select(node => node.CapabilityId).Should().Equal("cap_a", "cap_b");
        plans.Edges.Should().ContainSingle(edge =>
            edge.FromNodeId == "node_created_1" &&
            edge.ToNodeId == "node_created_2" &&
            edge.EdgeType == EdgeType.ControlFlow);
        store.Linked.Should().Be(("chain_ready", "task_created", "plan_created", "ses_created"));
        store.StateUpdates.Should().Contain(("chain_ready", AtomicTaskChainState.Materialized));
        broker.SubmitExecutionRequestCount.Should().Be(0);
    }

    [Theory]
    [InlineData(AtomicTaskChainState.DeterministicallyDenied)]
    [InlineData(AtomicTaskChainState.PreVerificationDenied)]
    [InlineData(AtomicTaskChainState.Candidate)]
    public void Materialize_NonPreverifiedChain_DoesNotCreateExecutionRecords(AtomicTaskChainState state)
    {
        var store = new RecordingAtomicTaskChainStore(new AtomicTaskChain
        {
            ChainId = "chain_blocked",
            SourceDigest = "digest",
            State = state
        });
        var broker = new RecordingBrokerService();
        var materializer = new AtomicTaskChainMaterializer(
            store,
            broker,
            new RecordingAtomicExecutionSessionService(),
            new RecordingPlanService());

        var result = materializer.Materialize("chain_blocked", DraftWithTwoNodes());

        result.Succeeded.Should().BeFalse();
        broker.CreatedTasks.Should().BeEmpty();
        broker.SubmitExecutionRequestCount.Should().Be(0);
        store.Linked.Should().BeNull();
        store.StateUpdates.Should().NotContain(("chain_blocked", AtomicTaskChainState.Materialized));
    }

    [Fact]
    public void Materialize_WhenPlanCreationFails_MarksChainFailedAndCreatesNoExecutionRequests()
    {
        var store = new RecordingAtomicTaskChainStore(new AtomicTaskChain
        {
            ChainId = "chain_ready",
            SourceDigest = "digest",
            State = AtomicTaskChainState.Preverified
        });
        var broker = new RecordingBrokerService();
        var plans = new RecordingPlanService { ThrowOnCreatePlan = true };
        var materializer = new AtomicTaskChainMaterializer(
            store,
            broker,
            new RecordingAtomicExecutionSessionService(),
            plans);

        var result = materializer.Materialize("chain_ready", DraftWithTwoNodes());

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Contain("plan failed");
        store.StateUpdates.Should().Contain(("chain_ready", AtomicTaskChainState.MaterializationFailed));
        store.Linked.Should().BeNull();
        broker.SubmitExecutionRequestCount.Should().Be(0);
    }

    private static AtomicTaskChainDraft DraftWithTwoNodes() => new()
    {
        TaskType = "doc_gen",
        PrincipalId = "principal_line_user",
        TraceId = "trace_atomic",
        Scope = new AtomicTaskScope
        {
            Root = "D:/workspace/project",
            Channel = "line",
            UserId = "user_123"
        },
        Template = new AtomicIntentTemplate
        {
            TaskType = "doc_gen",
            Proposition = "generate draft",
            Capability = new AtomicCapabilityRoute { CapabilityId = "cap_a", Route = "route_a" }
        },
        PlanNodes =
        [
            new AtomicPlanNodeDraft
            {
                NodeId = "draft_node_a",
                CapabilityId = "cap_a",
                Intent = "first",
                RequestPayload = """{"n":1}""",
                OutputContextKey = "first_output",
                MaxRetries = 2
            },
            new AtomicPlanNodeDraft
            {
                NodeId = "draft_node_b",
                CapabilityId = "cap_b",
                Intent = "second",
                RequestPayload = """{"n":2}""",
                MaxRetries = 1
            }
        ],
        PlanEdges =
        [
            new AtomicPlanEdgeDraft
            {
                FromNodeId = "draft_node_a",
                ToNodeId = "draft_node_b",
                EdgeType = AtomicPlanEdgeType.ControlFlow
            }
        ]
    };

    private sealed class RecordingAtomicTaskChainStore(AtomicTaskChain chain) : IAtomicTaskChainStore
    {
        public (string ChainId, string TaskId, string PlanId, string SessionId)? Linked { get; private set; }
        public List<(string ChainId, AtomicTaskChainState State)> StateUpdates { get; } = [];

        public AtomicTaskChain CreateCandidateChain(string sourceDigest, IEnumerable<AtomicTaskStep> steps) => throw new NotSupportedException();
        public AtomicTaskChain? GetChain(string chainId) => chain.ChainId == chainId ? chain : null;
        public List<AtomicTaskStep> GetSteps(string chainId) => [];

        public bool UpdateState(string chainId, AtomicTaskChainState state)
        {
            StateUpdates.Add((chainId, state));
            chain.State = state;
            return true;
        }

        public bool LinkMaterializedIds(string chainId, string taskId, string planId, string sessionId)
        {
            Linked = (chainId, taskId, planId, sessionId);
            return true;
        }

        public AtomicVerificationRecord AddVerificationRecord(AtomicVerificationRecord record) => record;
        public List<AtomicVerificationRecord> GetVerificationRecords(string chainId) => [];
        public List<AtomicTaskChain> ListRecent(int limit = 50, AtomicTaskChainState? state = null) => [];
        public List<AtomicTaskChain> ListByTask(string taskId) => [];
        public List<AtomicTaskChain> ListByPlan(string planId) => [];
        public List<AtomicTaskChain> ListCandidateChains() => [];
    }

    private sealed class RecordingAtomicExecutionSessionService : IAtomicExecutionSessionService
    {
        public List<AtomicExecutionSessionRequest> Requests { get; } = [];

        public AtomicExecutionSessionResult CreateSession(AtomicExecutionSessionRequest request)
        {
            Requests.Add(request);
            return new AtomicExecutionSessionResult
            {
                Session = new ContainerSession
                {
                    SessionId = "ses_created",
                    TaskId = request.TaskId,
                    PrincipalId = request.PrincipalId,
                    RoleId = "atomic-executor"
                },
                Grants = request.CapabilityIds.Select(capabilityId => new CapabilityGrant
                {
                    GrantId = $"grant_{capabilityId}",
                    TaskId = request.TaskId,
                    SessionId = "ses_created",
                    PrincipalId = request.PrincipalId,
                    CapabilityId = capabilityId
                }).ToList()
            };
        }
    }

    private sealed class RecordingBrokerService : IBrokerService
    {
        public List<BrokerTask> CreatedTasks { get; } = [];
        public int SubmitExecutionRequestCount { get; private set; }

        public BrokerTask CreateTask(
            string submittedBy,
            string taskType,
            string scopeDescriptor,
            string? assignedPrincipalId = null,
            string? assignedRoleId = null,
            string? runtimeDescriptor = null)
        {
            var task = new BrokerTask
            {
                TaskId = "task_created",
                SubmittedBy = submittedBy,
                TaskType = taskType,
                ScopeDescriptor = scopeDescriptor,
                RuntimeDescriptor = runtimeDescriptor ?? "{}",
                AssignedPrincipalId = assignedPrincipalId,
                AssignedRoleId = assignedRoleId,
                State = TaskState.Created
            };
            CreatedTasks.Add(task);
            return task;
        }

        public BrokerTask? GetTask(string taskId) => null;
        public bool CancelTask(string taskId, string cancelledBy, string reason) => false;

        public Task<ExecutionRequest> SubmitExecutionRequestAsync(
            string principalId,
            string taskId,
            string sessionId,
            string capabilityId,
            string intent,
            string requestPayload,
            string idempotencyKey,
            string traceId)
        {
            SubmitExecutionRequestCount++;
            throw new NotSupportedException();
        }

        public ExecutionRequest? GetExecutionRequest(string requestId) => null;
        public IReadOnlyList<ApprovalRequest> ListPendingApprovals() => [];
        public IReadOnlyList<ApprovalRequest> ListPendingApprovalsForApprover(string approverId, bool isAdmin) => [];
        public ApprovalDetail? GetApprovalDetail(string approvalId) => null;
        public IReadOnlyList<ApprovalDetail> ListPendingApprovalDetailsForApprover(string approverId, bool isAdmin) => [];
        public Task<ExecutionRequest?> ApproveExecutionAsync(string approvalId, string approverId, string reason, bool isAdmin = false) => Task.FromResult<ExecutionRequest?>(null);
        public ExecutionRequest? RejectExecution(string approvalId, string approverId, string reason, bool isAdmin = false) => null;
    }

    private sealed class RecordingPlanService : IPlanService
    {
        public bool ThrowOnCreatePlan { get; set; }
        public List<Plan> CreatedPlans { get; } = [];
        public List<PlanNode> Nodes { get; } = [];
        public List<PlanEdge> Edges { get; } = [];

        public Plan CreatePlan(string taskId, string submittedBy, string title, string? description)
        {
            if (ThrowOnCreatePlan)
            {
                throw new InvalidOperationException("plan failed");
            }

            var plan = new Plan
            {
                PlanId = "plan_created",
                TaskId = taskId,
                SubmittedBy = submittedBy,
                Title = title,
                Description = description,
                State = PlanState.Draft
            };
            CreatedPlans.Add(plan);
            return plan;
        }

        public Plan? GetPlan(string planId) => null;
        public bool UpdatePlanState(string planId, PlanState newState) => true;

        public PlanNode AddNode(string planId, string capabilityId, string intent, string requestPayload, string? outputContextKey, int maxRetries)
        {
            var node = new PlanNode
            {
                NodeId = $"node_created_{Nodes.Count + 1}",
                PlanId = planId,
                CapabilityId = capabilityId,
                Intent = intent,
                RequestPayload = requestPayload,
                OutputContextKey = outputContextKey,
                MaxRetries = maxRetries,
                State = NodeState.Pending
            };
            Nodes.Add(node);
            return node;
        }

        public List<PlanNode> GetNodes(string planId) => Nodes;
        public PlanNode? FindNodeByRequestId(string requestId) => null;
        public bool UpdateNodeState(string nodeId, NodeState state, string? requestId) => true;
        public bool IncrementRetryCount(string nodeId) => true;

        public PlanEdge AddEdge(string planId, string fromNodeId, string toNodeId, EdgeType edgeType, string? contextKey, string? condition)
        {
            var edge = new PlanEdge
            {
                EdgeId = $"edge_created_{Edges.Count + 1}",
                PlanId = planId,
                FromNodeId = fromNodeId,
                ToNodeId = toNodeId,
                EdgeType = edgeType,
                ContextKey = contextKey,
                Condition = condition
            };
            Edges.Add(edge);
            return edge;
        }

        public List<PlanEdge> GetEdges(string planId) => Edges;
        public List<PlanEdge> GetIncomingEdges(string nodeId) => [];
        public (bool IsValid, string? Error) ValidateDag(string planId) => (true, null);
        public List<PlanNode> GetReadyNodes(string planId) => [];
        public Checkpoint CreateCheckpoint(string planId, string nodeId, string snapshotRef) => throw new NotSupportedException();
        public List<Checkpoint> GetCheckpoints(string planId) => [];
    }
}
