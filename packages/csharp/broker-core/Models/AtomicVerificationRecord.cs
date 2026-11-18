using BaseOrm;

namespace BrokerCore.Models;

[Table("atomic_verification_records")]
public class AtomicVerificationRecord
{
    [Key(AutoIncrement = false)]
    [Column("verification_id")]
    public string VerificationId { get; set; } = string.Empty;

    [Column("chain_id")]
    [Required]
    public string ChainId { get; set; } = string.Empty;

    [Column("phase")]
    public int PhaseValue { get; set; }

    [Ignore]
    public AtomicVerificationPhase Phase
    {
        get => (AtomicVerificationPhase)PhaseValue;
        set => PhaseValue = (int)value;
    }

    [Column("decision")]
    public int DecisionValue { get; set; }

    [Ignore]
    public AtomicVerificationDecision Decision
    {
        get => (AtomicVerificationDecision)DecisionValue;
        set => DecisionValue = (int)value;
    }

    [Column("score")]
    public double? Score { get; set; }

    [Column("model_name")]
    public string ModelName { get; set; } = string.Empty;

    [Column("evidence_digest")]
    public string EvidenceDigest { get; set; } = string.Empty;

    [Column("raw_response_or_reason")]
    public string RawResponseOrReason { get; set; } = string.Empty;

    [Column("created_at")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
