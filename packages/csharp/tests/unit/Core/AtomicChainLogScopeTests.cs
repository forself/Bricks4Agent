using BrokerCore.Services;

namespace Unit.Tests.Core;

public class AtomicChainLogScopeTests
{
    [Fact]
    public void Create_ReturnsFixedMetadataKeysWithNullsForMissingValues()
    {
        var metadata = AtomicChainLogScope.Create(
            chainId: "chain_1",
            stepId: "step_1",
            traceId: "trace_1",
            principalId: "principal_1",
            sourceChannel: "line",
            sourceUserId: "user_1");

        metadata.Keys.Should().BeEquivalentTo(
        [
            "chain_id",
            "step_id",
            "trace_id",
            "task_id",
            "plan_id",
            "node_id",
            "request_id",
            "approval_id",
            "verifier_record_id",
            "principal_id",
            "source_channel",
            "source_user_id"
        ]);
        metadata["chain_id"].Should().Be("chain_1");
        metadata["step_id"].Should().Be("step_1");
        metadata["trace_id"].Should().Be("trace_1");
        metadata["task_id"].Should().BeNull();
        metadata["principal_id"].Should().Be("principal_1");
        metadata["source_channel"].Should().Be("line");
        metadata["source_user_id"].Should().Be("user_1");
    }
}
