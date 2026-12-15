using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using BrokerCore.Models;

namespace Broker.Services.Atomic;

internal sealed record AtomicEvidence(string TaskType, string CapabilityId, string Route, string ScopeRoot,
    string Principal, bool Confirmed, JsonElement Draft, string Payload, AtomicCompletion? Completion = null);

internal sealed record AtomicCompletion(string PlanId, string TaskId, string RequestId, ExecutionState State, string Result);

public sealed class DeterministicAtomicVerificationClient(AtomicIntentOntologyProvider provider) : IAtomicVerificationClient
{
    private static readonly JsonSerializerOptions Strict = new()
    {
        AllowDuplicateProperties = false, RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public Task<AtomicVerificationClientResponse> VerifyAsync(AtomicTaskChainVerificationPrompt prompt,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var allowed = false;
        try
        {
            if (!string.IsNullOrWhiteSpace(prompt.ChainId) && !string.IsNullOrWhiteSpace(prompt.Purpose)
                && !string.IsNullOrWhiteSpace(prompt.Evidence)
                && JsonSerializer.Deserialize<AtomicEvidence>(prompt.Evidence, Strict) is { Confirmed: true } evidence)
                allowed = Verify(prompt, evidence);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or InvalidDataException)
        {
            allowed = false;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var digest = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(prompt)));
        return Task.FromResult(new AtomicVerificationClientResponse("deterministic-atomic-v1",
            JsonSerializer.Serialize(new
            {
                decision = allowed ? "allow" : "deny", evidence_digest = "sha256:" + digest,
                reason = allowed ? "atomic_evidence_verified" : "atomic_evidence_missing_or_inconsistent"
            })));
    }

    private bool Verify(AtomicTaskChainVerificationPrompt prompt, AtomicEvidence e)
    {
        var template = provider.GetOntology().FindTemplate(e.TaskType);
        if (template == null || template.TaskType != e.TaskType || template.Proposition != prompt.Proposition ||
            template.Capability.CapabilityId != e.CapabilityId || template.Capability.Route != e.Route ||
            !Path.IsPathFullyQualified(e.ScopeRoot)) return false;

        var payload = JsonSerializer.Deserialize<JsonElement>(e.Payload, Strict);
        var args = payload.GetProperty("args");
        var draft = args.GetProperty("draft");
        var profile = args.GetProperty("profile");
        var id = Required(draft, "draft_id");
        var user = Required(draft, "user_id");
        var channel = Required(draft, "channel");
        var original = Required(draft, "original_message");
        var paths = draft.GetProperty("managed_paths");
        var scope = Optional(paths, "project_root") ?? Optional(paths, "user_root") ?? Required(paths, "access_root");
        if (!JsonElement.DeepEquals(draft, e.Draft) || scope != e.ScopeRoot || Required(args, "root") != scope ||
            e.Principal != $"{channel}:{user}" || Required(profile, "user_id") != user || Required(profile, "channel") != channel ||
            Required(args, "channel") != channel || Required(args, "user_id") != user ||
            (Optional(draft, "description") ?? Optional(draft, "summary") ?? original) != prompt.Purpose ||
            Required(draft, "task_type") != e.TaskType || Required(payload, "task_type") != e.TaskType ||
            Required(payload, "route") != e.Route || Required(payload, "tool_name") != e.Route ||
            Required(payload, "proposition") != prompt.Proposition || Required(args, "proposition") != prompt.Proposition ||
            Required(args, "behavior") != template.Behavior || Required(args, "subject") != template.Subject ||
            Required(args, "object") != template.Object || payload.EnumerateObject().Count() != 5 ||
            args.EnumerateObject().Count() != 9) return false;

        if (prompt.Phase == AtomicVerificationPhase.Pre) return e.Completion is null;
        if (prompt.Phase != AtomicVerificationPhase.Post || e.Completion is not { } c ||
            string.IsNullOrWhiteSpace(c.PlanId) || string.IsNullOrWhiteSpace(c.TaskId) ||
            string.IsNullOrWhiteSpace(c.RequestId) || c.State != ExecutionState.Succeeded) return false;

        var result = JsonSerializer.Deserialize<JsonElement>(c.Result, Strict);
        var delivery = Field(result, "Delivery");
        var artifact = Field(delivery, "Artifact");
        var notification = Field(delivery, "Notification");
        var file = e.TaskType switch
        {
            "doc_gen" when Required(result, "Content").Length > 0 && Required(result, "Format").Length > 0 => Required(result, "FileName"),
            "code_gen" when Required(result, "EntryFileName").Length > 0 => Required(result, "DeliveredFileName"),
            "site_rebuild" when Required(result, "SourceUrl").Length > 0 => Required(result, "PackageFileName"),
            "system_scaffold" when Field(result, "ProgressMessages").ValueKind == JsonValueKind.Array => Required(result, "PackageFileName"),
            _ => throw new InvalidDataException()
        };
        var related = Optional(artifact, "RelatedTaskId");
        return Field(result, "Success").GetBoolean() && Field(delivery, "Success").GetBoolean() &&
            Field(artifact, "Success").GetBoolean() && Required(delivery, "OverallStatus") == "completed" &&
            Required(artifact, "OverallStatus") == "completed" && Required(artifact, "ArtifactId").Length > 0 &&
            Required(artifact, "RelatedDraftId") == id && Required(artifact, "RelatedTaskType") == e.TaskType &&
            (related == c.TaskId || related == null && e.TaskType == "doc_gen") &&
            Required(artifact, "Channel") == channel && Required(artifact, "UserId") == user &&
            Required(delivery, "UserId") == user && Required(notification, "UserId") == user &&
            Required(artifact, "NotificationId") == Required(notification, "NotificationId") &&
            Required(delivery, "FileName") == file && Required(artifact, "FileName") == file &&
            Required(delivery, "FilePath") == Required(artifact, "FilePath");
    }

    private static JsonElement Field(JsonElement obj, string name)
    {
        var snake = JsonNamingPolicy.SnakeCaseLower.ConvertName(name);
        var found = obj.TryGetProperty(name, out var value);
        if (snake != name && obj.TryGetProperty(snake, out var alternative))
            return found ? throw new InvalidDataException() : alternative;
        return value;
    }

    private static string? Optional(JsonElement obj, string name)
    {
        var value = Field(obj, name);
        var text = value.ValueKind == JsonValueKind.Undefined ? null : value.GetString();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static string Required(JsonElement obj, string name) => Optional(obj, name) ?? throw new InvalidDataException();
}
