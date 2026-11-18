namespace BrokerCore.Services;

public interface IAtomicTaskChainMaterializer
{
    AtomicTaskChainMaterializationResult Materialize(string chainId, AtomicTaskChainDraft draft);
}

public sealed class AtomicTaskChainMaterializationResult
{
    public bool Succeeded { get; set; }
    public string? TaskId { get; set; }
    public string? PlanId { get; set; }
    public string? SessionId { get; set; }
    public string? Error { get; set; }
}
