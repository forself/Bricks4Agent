using System.Collections.ObjectModel;

namespace BrokerCore.Services;

public static class AtomicChainLogScope
{
    public static IReadOnlyDictionary<string, string?> Create(
        string? chainId = null,
        string? stepId = null,
        string? traceId = null,
        string? taskId = null,
        string? planId = null,
        string? nodeId = null,
        string? requestId = null,
        string? approvalId = null,
        string? verifierRecordId = null,
        string? principalId = null,
        string? sourceChannel = null,
        string? sourceUserId = null)
    {
        var metadata = new Dictionary<string, string?>
        {
            ["chain_id"] = chainId,
            ["step_id"] = stepId,
            ["trace_id"] = traceId,
            ["task_id"] = taskId,
            ["plan_id"] = planId,
            ["node_id"] = nodeId,
            ["request_id"] = requestId,
            ["approval_id"] = approvalId,
            ["verifier_record_id"] = verifierRecordId,
            ["principal_id"] = principalId,
            ["source_channel"] = sourceChannel,
            ["source_user_id"] = sourceUserId
        };

        return new ReadOnlyDictionary<string, string?>(metadata);
    }
}
