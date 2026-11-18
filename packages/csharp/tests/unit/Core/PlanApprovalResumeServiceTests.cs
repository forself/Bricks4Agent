using BrokerCore.Models;
using BrokerCore.Services;
using Unit.Tests.Helpers;

namespace Unit.Tests.Core;

public class PlanApprovalResumeServiceTests
{
    [Fact]
    public void FindWaitingNodeByRequestId_ReturnsWaitingApprovalNode()
    {
        using var db = TestDb.CreateInMemory();
        var planService = new PlanService(db, Substitute.For<IAuditService>());
        var plan = planService.CreatePlan("task_resume", "principal_test", "Resume plan", null);
        var node = planService.AddNode(
            plan.PlanId,
            "file.write",
            "write governed file",
            """{"route":"write_file","args":{"path":"docs/out.txt"}}""",
            outputContextKey: null,
            maxRetries: 1);
        planService.UpdateNodeState(node.NodeId, NodeState.WaitingApproval, "req_pending_approval");

        IPlanApprovalResumeService service = new PlanApprovalResumeService(planService);

        var found = service.FindWaitingNodeByRequestId("req_pending_approval");

        found.Should().NotBeNull();
        found!.NodeId.Should().Be(node.NodeId);
        found.State.Should().Be(NodeState.WaitingApproval);
    }

    [Fact]
    public void FindWaitingNodeByRequestId_ReturnsNullForNonWaitingNode()
    {
        using var db = TestDb.CreateInMemory();
        var planService = new PlanService(db, Substitute.For<IAuditService>());
        var plan = planService.CreatePlan("task_resume", "principal_test", "Resume plan", null);
        var node = planService.AddNode(
            plan.PlanId,
            "file.write",
            "write governed file",
            """{"route":"write_file","args":{"path":"docs/out.txt"}}""",
            outputContextKey: null,
            maxRetries: 1);
        planService.UpdateNodeState(node.NodeId, NodeState.Succeeded, "req_done");

        IPlanApprovalResumeService service = new PlanApprovalResumeService(planService);

        service.FindWaitingNodeByRequestId("req_done").Should().BeNull();
    }
}
