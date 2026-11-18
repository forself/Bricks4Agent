namespace BrokerCore.Services;

public interface IAtomicTaskChainValidator
{
    AtomicTaskChainValidationResult Validate(AtomicTaskChainDraft draft);
}

public sealed class AtomicTaskChainValidationResult
{
    public bool IsValid => Errors.Count == 0;
    public List<string> Errors { get; } = [];
}
