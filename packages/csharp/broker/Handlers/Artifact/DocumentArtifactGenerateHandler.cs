using System.Text.Json;
using Broker.Helpers;
using Broker.Services;
using BrokerCore.Contracts;

namespace Broker.Handlers.Artifact;

public sealed class DocumentArtifactGenerateHandler : BrokerCore.Services.IRouteHandler
{
    public string Route => "artifact_document_generate";

    private readonly HighLevelDocumentArtifactService? service;

    public DocumentArtifactGenerateHandler()
    {
    }

    public DocumentArtifactGenerateHandler(HighLevelDocumentArtifactService? service)
    {
        this.service = service;
    }

    public async Task<ExecutionResult> HandleAsync(ApprovedRequest request, CancellationToken ct = default)
    {
        if (!string.Equals(request.Route, Route, StringComparison.OrdinalIgnoreCase))
            return ExecutionResult.Fail(request.RequestId, "Approved route does not match handler route.");

        try
        {
            using var doc = JsonDocument.Parse(request.Payload);
            if (!PayloadHelper.IsPayloadRouteValid(doc.RootElement, request.Route))
                return ExecutionResult.Fail(request.RequestId, "Payload route does not match approved route.");

            var input = ArtifactCapabilityPayload.BuildInput(doc.RootElement, "doc_gen", requireProjectRoot: false);
            if (service == null)
                return ExecutionResult.Fail(request.RequestId, "HighLevelDocumentArtifactService not available.");

            var result = await service.GenerateAndDeliverAsync(input.Draft, input.Profile, ct);
            return result.Success
                ? ExecutionResult.Ok(request.RequestId, JsonSerializer.Serialize(result))
                : ExecutionResult.Fail(request.RequestId, "artifact_generation_or_release_failed");
        }
        catch (ArgumentException ex)
        {
            return ExecutionResult.Fail(request.RequestId, ex.Message);
        }
        catch (JsonException ex)
        {
            return ExecutionResult.Fail(request.RequestId, $"invalid json payload: {ex.Message}");
        }
    }
}

internal sealed record ArtifactCapabilityInput(
    HighLevelTaskDraft Draft,
    HighLevelUserProfile Profile,
    string RelatedTaskId);

internal static class ArtifactCapabilityPayload
{
    internal static ArtifactCapabilityInput BuildInput(
        JsonElement root,
        string expectedTaskType,
        bool requireProjectRoot)
    {
        var args = PayloadHelper.GetArgsElement(root);
        var draftElement = RequiredObject(args, "draft");
        var profileElement = RequiredObject(args, "profile");

        var draft = new HighLevelTaskDraft
        {
            DraftId = OptionalString(draftElement, "draft_id") ?? string.Empty,
            Channel = RequiredString(draftElement, "channel", "draft.channel"),
            UserId = RequiredString(draftElement, "user_id", "draft.user_id"),
            OriginalMessage = RequiredString(draftElement, "original_message", "draft.original_message"),
            Summary = OptionalString(draftElement, "summary") ?? string.Empty,
            TaskType = RequiredString(draftElement, "task_type", "draft.task_type"),
            Title = OptionalString(draftElement, "title") ?? string.Empty,
            Description = OptionalString(draftElement, "description") ?? string.Empty,
            RequiresProjectName = OptionalBool(draftElement, "requires_project_name") ?? false,
            ProjectName = OptionalString(draftElement, "project_name"),
            ProjectFolderName = OptionalString(draftElement, "project_folder_name"),
            ScopeDescriptor = OptionalRawJson(draftElement, "scope_descriptor") ?? "{}",
            RuntimeDescriptor = OptionalRawJson(draftElement, "runtime_descriptor") ?? "{}",
            ManagedPaths = BuildManagedPaths(OptionalObject(draftElement, "managed_paths"))
        };

        if (!string.Equals(draft.TaskType, expectedTaskType, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"draft.task_type must be {expectedTaskType}.");

        if (requireProjectRoot && string.IsNullOrWhiteSpace(draft.ManagedPaths.ProjectRoot))
            throw new ArgumentException("missing required arg: draft.managed_paths.project_root");

        if (draftElement.TryGetProperty("scaffold_spec", out var scaffoldSpec) &&
            scaffoldSpec.ValueKind == JsonValueKind.Object)
        {
            draft.ScaffoldSpec = JsonSerializer.Deserialize<HighLevelSystemScaffoldSpec>(
                scaffoldSpec.GetRawText(),
                JsonOptions());
        }

        var profile = new HighLevelUserProfile
        {
            Channel = OptionalString(profileElement, "channel") ?? draft.Channel,
            UserId = RequiredString(profileElement, "user_id", "profile.user_id"),
            PreferredDisplayName = OptionalString(profileElement, "preferred_display_name"),
            PreferredUserCode = OptionalString(profileElement, "preferred_user_code"),
            AccessTier = OptionalString(profileElement, "access_tier") ?? HighLevelAccessTier.Basic,
            RegistrationStatus = OptionalString(profileElement, "registration_status") ?? HighLevelRegistrationStatus.Approved
        };

        var relatedTaskId = OptionalString(args, "related_task_id") ?? string.Empty;
        return new ArtifactCapabilityInput(draft, profile, relatedTaskId);
    }

    private static HighLevelManagedPaths BuildManagedPaths(JsonElement? element)
    {
        if (element is null)
            return new HighLevelManagedPaths();

        var paths = element.Value;
        return new HighLevelManagedPaths
        {
            AccessRoot = OptionalString(paths, "access_root") ?? string.Empty,
            ChannelRoot = OptionalString(paths, "channel_root") ?? string.Empty,
            UserFolderName = OptionalString(paths, "user_folder_name") ?? string.Empty,
            UserRoot = OptionalString(paths, "user_root") ?? string.Empty,
            ConversationsRoot = OptionalString(paths, "conversations_root") ?? string.Empty,
            DocumentsRoot = OptionalString(paths, "documents_root") ?? string.Empty,
            ProjectsRoot = OptionalString(paths, "projects_root") ?? string.Empty,
            ProjectRoot = OptionalString(paths, "project_root") ?? string.Empty
        };
    }

    private static JsonElement RequiredObject(JsonElement element, string propertyName)
    {
        if (element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.Object)
            return value;

        throw new ArgumentException($"missing required arg: {propertyName}");
    }

    private static JsonElement? OptionalObject(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.Object
            ? value
            : null;

    private static string RequiredString(JsonElement element, string propertyName, string argName)
    {
        var value = OptionalString(element, propertyName);
        if (!string.IsNullOrWhiteSpace(value))
            return value;

        throw new ArgumentException($"missing required arg: {argName}");
    }

    private static string? OptionalString(JsonElement element, string propertyName)
        => PayloadHelper.TryGetString(element, propertyName);

    private static bool? OptionalBool(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value))
            return null;

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(value.GetString(), out var parsed) => parsed,
            _ => null
        };
    }

    private static string? OptionalRawJson(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value))
            return null;

        return value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : value.GetRawText();
    }

    private static JsonSerializerOptions JsonOptions()
        => new()
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
        };
}
