using BaseOrm;

namespace BrokerCore.Models;

[Table("atomic_task_steps")]
public class AtomicTaskStep
{
    [Key(AutoIncrement = false)]
    [Column("step_id")]
    public string StepId { get; set; } = string.Empty;

    [Column("chain_id")]
    [Required]
    public string ChainId { get; set; } = string.Empty;

    [Column("ordinal")]
    public int Ordinal { get; set; }

    [Column("proposition")]
    public string Proposition { get; set; } = string.Empty;

    [Column("behavior")]
    public string Behavior { get; set; } = string.Empty;

    [Column("subject")]
    public string Subject { get; set; } = string.Empty;

    [Column("object")]
    public string Object { get; set; } = string.Empty;

    [Column("capability_id")]
    public string CapabilityId { get; set; } = string.Empty;

    [Column("route")]
    public string Route { get; set; } = string.Empty;

    [Column("payload_json")]
    public string PayloadJson { get; set; } = "{}";

    [Column("expected_effect")]
    public string ExpectedEffect { get; set; } = string.Empty;

    [Column("evidence_ref")]
    public string EvidenceRef { get; set; } = string.Empty;

    [Column("dependencies_json")]
    public string DependenciesJson { get; set; } = "[]";

    [Column("compiled_node_json")]
    public string CompiledNodeJson { get; set; } = "{}";

    [Column("policy_risk_summary")]
    public string PolicyRiskSummary { get; set; } = string.Empty;

    [Column("created_at")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
