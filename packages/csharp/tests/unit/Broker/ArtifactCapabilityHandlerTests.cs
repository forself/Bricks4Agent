using System.Reflection;
using System.Text.Json;
using Broker.Handlers.Artifact;
using Broker.Services;
using BrokerCore.Contracts;

namespace Unit.Tests.Broker;

public class ArtifactCapabilityHandlerTests
{
    [Fact]
    public async Task DocumentHandler_RejectsPayloadRouteMismatch()
    {
        var handler = new DocumentArtifactGenerateHandler();

        var result = await handler.HandleAsync(Request(
            "artifact_document_generate",
            """{"route":"artifact_code_generate","args":{"draft":{},"profile":{}}}"""));

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Be("Payload route does not match approved route.");
    }

    [Fact]
    public async Task CodeHandler_RejectsMissingRequiredDraftArgs()
    {
        var handler = new CodeArtifactGenerateHandler();

        var result = await handler.HandleAsync(Request(
            "artifact_code_generate",
            """{"route":"artifact_code_generate","args":{"draft":{"channel":"line","user_id":"user-1","task_type":"code_gen"},"profile":{"user_id":"user-1"}}}"""));

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("missing required arg");
        result.ErrorMessage.Should().Contain("draft.original_message");
    }

    [Fact]
    public void CodeHandler_ReconstructsDraftProfileAndTempWorkspacePath()
    {
        var workspaceRoot = Path.Combine(Path.GetTempPath(), "b4a-artifact-handler-tests", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(workspaceRoot);
            using var doc = JsonDocument.Parse($$"""
            {
              "route": "artifact_code_generate",
              "tool_name": "artifact_code_generate",
              "args": {
                "related_task_id": "task-123",
                "draft": {
                  "draft_id": "draft-123",
                  "channel": "line",
                  "user_id": "user-1",
                  "original_message": "Build a tic tac toe page",
                  "summary": "Tic tac toe",
                  "task_type": "code_gen",
                  "title": "Game",
                  "description": "A small browser game",
                  "project_name": "Game",
                  "project_folder_name": "game",
                  "managed_paths": {
                    "access_root": {{JsonSerializer.Serialize(workspaceRoot)}},
                    "user_root": {{JsonSerializer.Serialize(Path.Combine(workspaceRoot, "line", "user-1"))}},
                    "documents_root": {{JsonSerializer.Serialize(Path.Combine(workspaceRoot, "line", "user-1", "documents"))}},
                    "projects_root": {{JsonSerializer.Serialize(Path.Combine(workspaceRoot, "line", "user-1", "projects"))}},
                    "project_root": {{JsonSerializer.Serialize(Path.Combine(workspaceRoot, "line", "user-1", "projects", "game"))}}
                  }
                },
                "profile": {
                  "channel": "line",
                  "user_id": "user-1",
                  "preferred_display_name": "User One",
                  "preferred_user_code": "u001",
                  "access_tier": "member"
                }
              }
            }
            """);

            var input = InvokeBuildInput(doc.RootElement, "code_gen", requireProjectRoot: true);
            var draft = GetProperty<HighLevelTaskDraft>(input, "Draft");
            var profile = GetProperty<HighLevelUserProfile>(input, "Profile");

            draft.TaskType.Should().Be("code_gen");
            draft.OriginalMessage.Should().Contain("tic tac toe");
            draft.ManagedPaths.ProjectRoot.Should().Be(Path.Combine(workspaceRoot, "line", "user-1", "projects", "game"));
            profile.UserId.Should().Be("user-1");
            profile.AccessTier.Should().Be("member");
            GetProperty<string>(input, "RelatedTaskId").Should().Be("task-123");
        }
        finally
        {
            if (Directory.Exists(workspaceRoot))
                Directory.Delete(workspaceRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData(typeof(DocumentArtifactGenerateHandler), "artifact_document_generate")]
    [InlineData(typeof(CodeArtifactGenerateHandler), "artifact_code_generate")]
    [InlineData(typeof(SystemScaffoldGenerateHandler), "artifact_system_scaffold_generate")]
    [InlineData(typeof(SiteRebuildGenerateHandler), "artifact_site_rebuild_generate")]
    public void ArtifactHandlers_ExposeApprovedRoutes(Type handlerType, string route)
    {
        var handler = Activator.CreateInstance(handlerType);

        handler.Should().BeAssignableTo<BrokerCore.Services.IRouteHandler>();
        ((BrokerCore.Services.IRouteHandler)handler!).Route.Should().Be(route);
    }

    private static object InvokeBuildInput(JsonElement root, string taskType, bool requireProjectRoot)
    {
        var method = typeof(DocumentArtifactGenerateHandler).Assembly
            .GetType("Broker.Handlers.Artifact.ArtifactCapabilityPayload")
            ?.GetMethod("BuildInput", BindingFlags.Static | BindingFlags.NonPublic);

        method.Should().NotBeNull();
        var result = method!.Invoke(null, [root, taskType, requireProjectRoot]);
        result.Should().NotBeNull();
        return result!;
    }

    private static T GetProperty<T>(object instance, string propertyName)
    {
        var value = instance.GetType().GetProperty(propertyName)?.GetValue(instance);
        value.Should().BeOfType<T>();
        return (T)value!;
    }

    private static ApprovedRequest Request(string route, string payload)
        => new()
        {
            RequestId = "req-1",
            CapabilityId = route.Replace('_', '.'),
            Route = route,
            Payload = payload,
            Scope = "{}",
            TraceId = "trace-1",
            PrincipalId = "principal-1",
            TaskId = "task-1",
            SessionId = "session-1"
        };
}
