using BrokerCore.Data;
using BrokerCore.Models;

namespace BrokerCore.Services;

public class AtomicTaskChainStore : IAtomicTaskChainStore
{
    private readonly BrokerDb _db;

    public AtomicTaskChainStore(BrokerDb db)
    {
        _db = db;
    }

    public AtomicTaskChain CreateCandidateChain(string sourceDigest, IEnumerable<BrokerCore.Models.AtomicTaskStep> steps)
    {
        var now = DateTime.UtcNow;
        var chain = new AtomicTaskChain
        {
            ChainId = IdGen.New("atchain"),
            SourceDigest = sourceDigest,
            State = AtomicTaskChainState.Candidate,
            CreatedAt = now,
            UpdatedAt = now
        };

        _db.InTransaction(() =>
        {
            _db.Insert(chain);

            foreach (var sourceStep in steps)
            {
                sourceStep.StepId = string.IsNullOrWhiteSpace(sourceStep.StepId)
                    ? IdGen.New("atstep")
                    : sourceStep.StepId;
                sourceStep.ChainId = chain.ChainId;
                sourceStep.CreatedAt = now;
                _db.Insert(sourceStep);
            }
        });

        return chain;
    }

    public AtomicTaskChain? GetChain(string chainId)
        => _db.Get<AtomicTaskChain>(chainId);

    public List<BrokerCore.Models.AtomicTaskStep> GetSteps(string chainId)
        => _db.Query<BrokerCore.Models.AtomicTaskStep>(
            "SELECT * FROM atomic_task_steps WHERE chain_id = @chainId ORDER BY ordinal, created_at",
            new { chainId });

    public bool UpdateState(string chainId, AtomicTaskChainState state)
    {
        var affected = _db.Execute(
            "UPDATE atomic_task_chains SET state = @state, updated_at = @now WHERE chain_id = @chainId",
            new { state = (int)state, now = DateTime.UtcNow, chainId });

        return affected > 0;
    }

    public bool LinkMaterializedIds(string chainId, string taskId, string planId, string sessionId)
    {
        var affected = _db.Execute(
            @"UPDATE atomic_task_chains
              SET task_id = @taskId,
                  plan_id = @planId,
                  session_id = @sessionId,
                  state = @state,
                  updated_at = @now
              WHERE chain_id = @chainId",
            new
            {
                taskId,
                planId,
                sessionId,
                state = (int)AtomicTaskChainState.Materialized,
                now = DateTime.UtcNow,
                chainId
            });

        return affected > 0;
    }

    public AtomicVerificationRecord AddVerificationRecord(AtomicVerificationRecord record)
    {
        record.VerificationId = string.IsNullOrWhiteSpace(record.VerificationId)
            ? IdGen.New("atver")
            : record.VerificationId;
        record.CreatedAt = record.CreatedAt == default ? DateTime.UtcNow : record.CreatedAt;

        _db.Insert(record);
        return record;
    }

    public List<AtomicVerificationRecord> GetVerificationRecords(string chainId)
        => _db.Query<AtomicVerificationRecord>(
            "SELECT * FROM atomic_verification_records WHERE chain_id = @chainId ORDER BY created_at",
            new { chainId });

    public List<AtomicTaskChain> ListRecent(int limit = 50, AtomicTaskChainState? state = null)
    {
        var safeLimit = Math.Clamp(limit, 1, 200);
        if (state.HasValue)
        {
            return _db.Query<AtomicTaskChain>(
                "SELECT * FROM atomic_task_chains WHERE state = @state ORDER BY created_at DESC LIMIT @limit",
                new { state = (int)state.Value, limit = safeLimit });
        }

        return _db.Query<AtomicTaskChain>(
            "SELECT * FROM atomic_task_chains ORDER BY created_at DESC LIMIT @limit",
            new { limit = safeLimit });
    }

    public List<AtomicTaskChain> ListByTask(string taskId)
        => _db.Query<AtomicTaskChain>(
            "SELECT * FROM atomic_task_chains WHERE task_id = @taskId ORDER BY created_at DESC",
            new { taskId });

    public List<AtomicTaskChain> ListByPlan(string planId)
        => _db.Query<AtomicTaskChain>(
            "SELECT * FROM atomic_task_chains WHERE plan_id = @planId ORDER BY created_at DESC",
            new { planId });

    public List<AtomicTaskChain> ListCandidateChains()
        => _db.Query<AtomicTaskChain>(
            "SELECT * FROM atomic_task_chains WHERE state = @state ORDER BY created_at DESC",
            new { state = (int)AtomicTaskChainState.Candidate });
}
