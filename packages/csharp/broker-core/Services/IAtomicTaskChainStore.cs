using BrokerCore.Models;

namespace BrokerCore.Services;

public interface IAtomicTaskChainStore
{
    AtomicTaskChain CreateCandidateChain(string sourceDigest, IEnumerable<BrokerCore.Models.AtomicTaskStep> steps);
    AtomicTaskChain? GetChain(string chainId);
    List<BrokerCore.Models.AtomicTaskStep> GetSteps(string chainId);
    bool UpdateState(string chainId, AtomicTaskChainState state);
    bool LinkMaterializedIds(string chainId, string taskId, string planId, string sessionId);
    AtomicVerificationRecord AddVerificationRecord(AtomicVerificationRecord record);
    List<AtomicVerificationRecord> GetVerificationRecords(string chainId);
    List<AtomicTaskChain> ListRecent(int limit = 50, AtomicTaskChainState? state = null);
    List<AtomicTaskChain> ListByTask(string taskId);
    List<AtomicTaskChain> ListByPlan(string planId);
    List<AtomicTaskChain> ListCandidateChains();
}
