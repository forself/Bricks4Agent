using BrokerCore.Models;

namespace Broker.Services.Atomic;

public sealed class AtomicTaskChainResponseComposer
{
    public string ComposeFinalResponse(AtomicTaskChainVerificationResult verification)
    {
        ArgumentNullException.ThrowIfNull(verification);

        if (verification.Phase != AtomicVerificationPhase.Post)
            return $"Atomic task chain response is held pending post-completion verification. Evidence: {verification.EvidenceDigest}.";

        if (verification.Decision != AtomicVerificationDecision.Allow)
            return $"Atomic task chain response could not release. Evidence: {verification.EvidenceDigest}. Reason: {verification.RawResponseOrReason}";

        return $"Atomic task chain response released with verifier evidence {verification.EvidenceDigest}. {verification.RawResponseOrReason}";
    }
}
