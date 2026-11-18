using BrokerCore.Data;
using BrokerCore.Models;
using BrokerCore.Services;
using Unit.Tests.Helpers;

namespace Unit.Tests.Core;

public class AtomicTaskChainStoreTests
{
    [Fact]
    public void CreateCandidateChain_AllowsNullMaterializedIdsAndPersistsSteps()
    {
        using var db = TestDb.CreateInMemory();
        IAtomicTaskChainStore store = new AtomicTaskChainStore(db);
        var steps = new[]
        {
            NewStep(0, "read source"),
            NewStep(1, "write summary")
        };

        var chain = store.CreateCandidateChain("draft-plan", steps);

        chain.ChainId.Should().StartWith("atchain_");
        chain.TaskId.Should().BeNull();
        chain.PlanId.Should().BeNull();
        chain.SessionId.Should().BeNull();
        chain.State.Should().Be(AtomicTaskChainState.Candidate);
        chain.SourceDigest.Should().Be("draft-plan");

        var storedSteps = store.GetSteps(chain.ChainId);
        storedSteps.Should().HaveCount(2);
        storedSteps.Select(step => step.Ordinal).Should().Equal(0, 1);
        storedSteps[0].CapabilityId.Should().Be("file.read");
        storedSteps[0].ExpectedEffect.Should().Be("summary exists");
        storedSteps[0].DependenciesJson.Should().Be("""["input"]""");
    }

    [Fact]
    public void UpdateState_PersistsNewChainState()
    {
        using var db = TestDb.CreateInMemory();
        IAtomicTaskChainStore store = new AtomicTaskChainStore(db);
        var chain = store.CreateCandidateChain("draft-plan", [NewStep(0, "read source")]);

        store.UpdateState(chain.ChainId, AtomicTaskChainState.Preverified);

        store.GetChain(chain.ChainId)!.State.Should().Be(AtomicTaskChainState.Preverified);
    }

    [Fact]
    public void ListCandidateChains_ReturnsOnlyCandidateChainsOrderedNewestFirst()
    {
        using var db = TestDb.CreateInMemory();
        IAtomicTaskChainStore store = new AtomicTaskChainStore(db);
        var first = store.CreateCandidateChain("first", [NewStep(0, "first")]);
        Thread.Sleep(5);
        var second = store.CreateCandidateChain("second", [NewStep(0, "second")]);
        var denied = store.CreateCandidateChain("denied", [NewStep(0, "denied")]);
        store.UpdateState(denied.ChainId, AtomicTaskChainState.DeterministicallyDenied);

        var candidates = store.ListCandidateChains();

        candidates.Select(chain => chain.ChainId).Should().Equal(second.ChainId, first.ChainId);
    }

    [Fact]
    public void LinkMaterializedIds_AllowsListByTaskAndPlan()
    {
        using var db = TestDb.CreateInMemory();
        IAtomicTaskChainStore store = new AtomicTaskChainStore(db);
        var chain = store.CreateCandidateChain("draft-plan", [NewStep(0, "read source")]);

        store.LinkMaterializedIds(chain.ChainId, "task-1", "plan-1", "session-1");

        var linked = store.GetChain(chain.ChainId)!;
        linked.TaskId.Should().Be("task-1");
        linked.PlanId.Should().Be("plan-1");
        linked.SessionId.Should().Be("session-1");
        linked.State.Should().Be(AtomicTaskChainState.Materialized);
        store.ListByTask("task-1").Should().ContainSingle(c => c.ChainId == chain.ChainId);
        store.ListByPlan("plan-1").Should().ContainSingle(c => c.ChainId == chain.ChainId);
    }

    [Fact]
    public void ListRecent_SupportsLimitAndStateFilter()
    {
        using var db = TestDb.CreateInMemory();
        IAtomicTaskChainStore store = new AtomicTaskChainStore(db);
        var first = store.CreateCandidateChain("first", [NewStep(0, "first")]);
        Thread.Sleep(5);
        var second = store.CreateCandidateChain("second", [NewStep(0, "second")]);
        Thread.Sleep(5);
        var completed = store.CreateCandidateChain("completed", [NewStep(0, "completed")]);
        store.UpdateState(completed.ChainId, AtomicTaskChainState.Completed);

        store.ListRecent(limit: 2).Select(chain => chain.ChainId)
            .Should().Equal(completed.ChainId, second.ChainId);
        store.ListRecent(state: AtomicTaskChainState.Candidate).Select(chain => chain.ChainId)
            .Should().Equal(second.ChainId, first.ChainId);
    }

    [Fact]
    public void AddVerificationRecord_LinksRecordToChain()
    {
        using var db = TestDb.CreateInMemory();
        IAtomicTaskChainStore store = new AtomicTaskChainStore(db);
        var chain = store.CreateCandidateChain("draft-plan", [NewStep(0, "read source")]);

        var record = store.AddVerificationRecord(new AtomicVerificationRecord
        {
            ChainId = chain.ChainId,
            Phase = AtomicVerificationPhase.Pre,
            Decision = AtomicVerificationDecision.Allow,
            Score = 0.92,
            ModelName = "verifier-model",
            EvidenceDigest = "sha256:abc",
            RawResponseOrReason = """{"decision":"allow"}"""
        });

        record.VerificationId.Should().StartWith("atver_");
        record.CreatedAt.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromSeconds(5));

        var records = store.GetVerificationRecords(chain.ChainId);
        records.Should().ContainSingle();
        records[0].ChainId.Should().Be(chain.ChainId);
        records[0].Decision.Should().Be(AtomicVerificationDecision.Allow);
        records[0].Score.Should().Be(0.92);
    }

    private static BrokerCore.Models.AtomicTaskStep NewStep(int ordinal, string proposition) => new()
    {
        Ordinal = ordinal,
        Proposition = proposition,
        Behavior = "read",
        Subject = "agent",
        Object = "document",
        CapabilityId = "file.read",
        Route = "read_file",
        PayloadJson = """{"path":"input.txt"}""",
        ExpectedEffect = "summary exists",
        EvidenceRef = "evidence:source",
        DependenciesJson = """["input"]""",
        CompiledNodeJson = """{"node":"n1"}""",
        PolicyRiskSummary = "low risk"
    };
}
