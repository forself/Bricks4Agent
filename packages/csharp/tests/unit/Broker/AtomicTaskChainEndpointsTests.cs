using System.Text.Json;
using Broker.Endpoints;
using BrokerCore.Models;
using BrokerCore.Services;

namespace Unit.Tests.Broker;

public class AtomicTaskChainEndpointsTests
{
    [Fact]
    public void TryParseState_AcceptsEnumNameAndRejectsUnknownState()
    {
        AtomicTaskChainEndpoints.TryParseState("completed", out var parsed, out var error)
            .Should().BeTrue();
        parsed.Should().Be(AtomicTaskChainState.Completed);
        error.Should().BeNull();

        AtomicTaskChainEndpoints.TryParseState("not-a-state", out parsed, out error)
            .Should().BeFalse();
        parsed.Should().BeNull();
        error.Should().Contain("Unknown atomic chain state");
    }

    [Fact]
    public void BuildDetailPayload_ReturnsChainStepsAndVerificationRecords()
    {
        var store = new FakeAtomicTaskChainStore();

        var payload = AtomicTaskChainEndpoints.BuildDetailPayload(store, "chain-1");

        var json = JsonSerializer.Serialize(payload);
        json.Should().Contain("chain-1");
        json.Should().Contain("artifact.document.generate");
        json.Should().Contain("verifier-model");
    }

    private sealed class FakeAtomicTaskChainStore : IAtomicTaskChainStore
    {
        private readonly AtomicTaskChain _chain = new()
        {
            ChainId = "chain-1",
            TaskId = "task-1",
            PlanId = "plan-1",
            SessionId = "session-1",
            SourceDigest = "sha256:test",
            State = AtomicTaskChainState.Completed,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        public AtomicTaskChain CreateCandidateChain(string sourceDigest, IEnumerable<AtomicTaskStep> steps) =>
            throw new NotSupportedException();

        public AtomicTaskChain? GetChain(string chainId) =>
            string.Equals(chainId, _chain.ChainId, StringComparison.Ordinal) ? _chain : null;

        public List<AtomicTaskStep> GetSteps(string chainId) =>
            string.Equals(chainId, _chain.ChainId, StringComparison.Ordinal)
                ? [new AtomicTaskStep
                {
                    StepId = "step-1",
                    ChainId = chainId,
                    Ordinal = 0,
                    Proposition = "generate document",
                    Behavior = "generate",
                    Subject = "document_artifact",
                    Object = "managed_workspace",
                    CapabilityId = "artifact.document.generate",
                    Route = "artifact_document_generate",
                    ExpectedEffect = "document exists",
                    EvidenceRef = "execution:req-1"
                }]
                : [];

        public bool UpdateState(string chainId, AtomicTaskChainState state) => true;

        public bool LinkMaterializedIds(string chainId, string taskId, string planId, string sessionId) => true;

        public AtomicVerificationRecord AddVerificationRecord(AtomicVerificationRecord record) => record;

        public List<AtomicVerificationRecord> GetVerificationRecords(string chainId) =>
            string.Equals(chainId, _chain.ChainId, StringComparison.Ordinal)
                ? [new AtomicVerificationRecord
                {
                    VerificationId = "ver-1",
                    ChainId = chainId,
                    Phase = AtomicVerificationPhase.Post,
                    Decision = AtomicVerificationDecision.Allow,
                    Score = 0.97,
                    ModelName = "verifier-model",
                    EvidenceDigest = "sha256:evidence",
                    RawResponseOrReason = """{"decision":"allow"}"""
                }]
                : [];

        public List<AtomicTaskChain> ListRecent(int limit = 50, AtomicTaskChainState? state = null) => [_chain];

        public List<AtomicTaskChain> ListByTask(string taskId) => [_chain];

        public List<AtomicTaskChain> ListByPlan(string planId) => [_chain];

        public List<AtomicTaskChain> ListCandidateChains() => [];
    }
}
