using System.Text.Json.Serialization;

namespace Broker.Services;

public interface IHighLevelExecutionModelPlanner
{
    Task<HighLevelExecutionModelRequest?> RecommendAsync(
        HighLevelTaskDraft draft,
        HighLevelMemoryState memory,
        CancellationToken cancellationToken = default);
}

public sealed class HighLevelExecutionModelPlanner(HighLevelExecutionModelPolicyOptions policyOptions)
    : IHighLevelExecutionModelPlanner
{
    public Task<HighLevelExecutionModelRequest?> RecommendAsync(
        HighLevelTaskDraft draft,
        HighLevelMemoryState memory,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Resolve(draft.TaskType));
    }

    // A null request leaves the Broker's configured default model untouched.
    private HighLevelExecutionModelRequest? Resolve(string taskType)
    {
        if (!policyOptions.Enabled || string.IsNullOrWhiteSpace(taskType) ||
            policyOptions.TaskTypeAliases is null || policyOptions.Catalog is null ||
            !policyOptions.TaskTypeAliases.TryGetValue(taskType, out var alias) ||
            string.IsNullOrWhiteSpace(alias))
            return null;

        HighLevelExecutionModelCatalogEntry? match = null;
        foreach (var entry in policyOptions.Catalog)
        {
            if (entry is not { Enabled: true } || !string.Equals(entry.Alias, alias, StringComparison.Ordinal))
                continue;

            // Ambiguous aliases cannot be resolved by catalog order, tier or description.
            if (match != null || string.IsNullOrWhiteSpace(entry.Model))
                return null;

            match = entry;
        }

        if (match == null)
            return null;

        return new HighLevelExecutionModelRequest
        {
            Alias = match.Alias,
            Model = match.Model,
            Tier = match.Tier,
            Provider = string.IsNullOrWhiteSpace(match.Provider) ? null : match.Provider.Trim(),
            Reason = $"HighLevelExecutionModelPolicy:TaskTypeAliases:{taskType}",
            RequestedBy = "broker-task-type-policy",
            ValidationStatus = "validated"
        };
    }
}

public sealed class HighLevelExecutionModelPolicyOptions
{
    public bool Enabled { get; set; } = true;
    public Dictionary<string, string> TaskTypeAliases { get; set; } = new(StringComparer.Ordinal);
    public List<HighLevelExecutionModelCatalogEntry> Catalog { get; set; } = [];
}

public sealed class HighLevelExecutionModelCatalogEntry
{
    public string Alias { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public string Tier { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// 服務這個模型的供應者（例如 ollama、anthropic），與 <c>LlmProxy:Provider</c> 同一種寫法。
    /// 受治理生成只在它與 LlmProxy 目前的供應者相同時採用推薦的模型；未標明時不採用。
    /// </summary>
    public string Provider { get; set; } = string.Empty;
}

public sealed class HighLevelExecutionModelRequest
{
    [JsonPropertyName("alias")]
    public string Alias { get; set; } = string.Empty;
    [JsonPropertyName("model")]
    public string Model { get; set; } = string.Empty;
    [JsonPropertyName("tier")]
    public string Tier { get; set; } = string.Empty;
    [JsonPropertyName("provider")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Provider { get; set; }
    [JsonPropertyName("reason")]
    public string Reason { get; set; } = string.Empty;
    [JsonPropertyName("requested_by")]
    public string RequestedBy { get; set; } = string.Empty;
    [JsonPropertyName("validation_status")]
    public string ValidationStatus { get; set; } = "pending";
}
