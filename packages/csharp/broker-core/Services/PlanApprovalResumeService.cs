using BrokerCore.Models;

namespace BrokerCore.Services;

public sealed class PlanApprovalResumeService : IPlanApprovalResumeService
{
    private readonly IPlanService _planService;

    public PlanApprovalResumeService(IPlanService planService)
    {
        _planService = planService;
    }

    public PlanNode? FindWaitingNodeByRequestId(string requestId)
    {
        var node = _planService.FindNodeByRequestId(requestId);
        return node?.State == NodeState.WaitingApproval ? node : null;
    }
}
