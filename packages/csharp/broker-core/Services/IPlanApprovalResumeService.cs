using BrokerCore.Models;

namespace BrokerCore.Services;

public interface IPlanApprovalResumeService
{
    PlanNode? FindWaitingNodeByRequestId(string requestId);
}
