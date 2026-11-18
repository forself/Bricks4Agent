using BaseOrm;

namespace BrokerCore.Models;

[Table("atomic_task_chains")]
public class AtomicTaskChain
{
    [Key(AutoIncrement = false)]
    [Column("chain_id")]
    public string ChainId { get; set; } = string.Empty;

    [Column("task_id")]
    public string? TaskId { get; set; }

    [Column("plan_id")]
    public string? PlanId { get; set; }

    [Column("session_id")]
    public string? SessionId { get; set; }

    [Column("source_digest")]
    public string SourceDigest { get; set; } = string.Empty;

    [Column("state")]
    public int StateValue { get; set; }

    [Ignore]
    public AtomicTaskChainState State
    {
        get => (AtomicTaskChainState)StateValue;
        set => StateValue = (int)value;
    }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    [Column("updated_at")]
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
