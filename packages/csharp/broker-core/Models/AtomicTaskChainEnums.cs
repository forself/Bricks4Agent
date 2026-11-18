namespace BrokerCore.Models;

public enum AtomicTaskChainState
{
    Candidate = 0,
    DeterministicallyDenied = 1,
    PreVerificationDenied = 2,
    Preverified = 3,
    MaterializationFailed = 4,
    Materialized = 5,
    Running = 6,
    PausedForApproval = 7,
    Completed = 8,
    Failed = 9,
    PostVerificationDenied = 10
}

public enum AtomicVerificationPhase
{
    Pre = 0,
    Post = 1
}

public enum AtomicVerificationDecision
{
    Allow = 0,
    Deny = 1,
    RequireApproval = 2
}
