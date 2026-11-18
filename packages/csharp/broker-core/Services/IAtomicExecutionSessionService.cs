using BrokerCore.Models;

namespace BrokerCore.Services;

public interface IAtomicExecutionSessionService
{
    AtomicExecutionSessionResult CreateSession(AtomicExecutionSessionRequest request);
}

public sealed class AtomicExecutionSessionRequest
{
    public string TaskId { get; set; } = string.Empty;
    public string PrincipalId { get; set; } = string.Empty;
    public AtomicTaskScope Scope { get; set; } = new();
    public IReadOnlyCollection<string> CapabilityIds { get; set; } = [];
}

public sealed class AtomicExecutionSessionResult
{
    public ContainerSession Session { get; set; } = new();
    public List<CapabilityGrant> Grants { get; set; } = [];
}
