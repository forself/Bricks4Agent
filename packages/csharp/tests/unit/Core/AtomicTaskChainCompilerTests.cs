using System.Text.Json;
using BrokerCore.Services;

namespace Unit.Tests.Core;

public class AtomicTaskChainCompilerTests
{
    [Fact]
    public void Compile_ForEachKnownTaskType_ProducesSingleDraftNodeWithCapabilityRoutePayload()
    {
        var compiler = new AtomicTaskChainCompiler();

        foreach (var template in Templates())
        {
            var result = compiler.Compile(new AtomicTaskChainCompileRequest
            {
                TaskId = "task_test",
                PlanId = "plan_test",
                SessionId = "ses_test",
                PrincipalId = "principal_test",
                TraceId = "trace_test",
                Scope = new AtomicTaskScope
                {
                    Root = "D:/workspace/project",
                    Channel = "line",
                    UserId = "user_test"
                },
                Template = template
            });

            result.TaskType.Should().Be(template.TaskType);
            result.AtomicSteps.Should().ContainSingle();
            result.PlanNodes.Should().ContainSingle();
            result.PlanEdges.Should().BeEmpty();

            var step = result.AtomicSteps.Single();
            step.Capability.Route.Should().Be(template.Capability.Route);
            step.PayloadRoute.Should().Be(template.Capability.Route);
            step.Payload.Should().NotBeNullOrWhiteSpace();

            using var payload = JsonDocument.Parse(step.Payload);
            payload.RootElement.GetProperty("route").GetString().Should().Be(template.Capability.Route);
            payload.RootElement.GetProperty("tool_name").GetString().Should().Be(template.Capability.Route);
            payload.RootElement.GetProperty("args").GetProperty("root").GetString().Should().Be("D:/workspace/project");

            var node = result.PlanNodes.Single();
            node.NodeId.Should().Be(step.StepId);
            node.PlanId.Should().Be("plan_test");
            node.CapabilityId.Should().Be(template.Capability.CapabilityId);
            node.RequestPayload.Should().Be(step.Payload);
        }
    }

    [Fact]
    public void Compile_UnsupportedTaskType_RejectsBeforeProducingDraft()
    {
        var compiler = new AtomicTaskChainCompiler();

        var act = () => compiler.Compile(new AtomicTaskChainCompileRequest
        {
            TaskId = "task_test",
            PlanId = "plan_test",
            SessionId = "ses_test",
            PrincipalId = "principal_test",
            TraceId = "trace_test",
            Scope = new AtomicTaskScope
            {
                Root = "D:/workspace/project",
                Channel = "line",
                UserId = "user_test"
            },
            Template = Template("rogue_task", "generate", "document", "draft", "artifact_document_generate")
        });

        act.Should().Throw<ArgumentException>()
            .WithMessage("*Unsupported atomic task type*");
    }

    [Fact]
    public void Compile_WithAdditionalArgs_MergesThemIntoPayloadArgs()
    {
        var compiler = new AtomicTaskChainCompiler();

        var result = compiler.Compile(new AtomicTaskChainCompileRequest
        {
            TaskId = "task_test",
            PlanId = "plan_test",
            SessionId = "ses_test",
            PrincipalId = "principal_test",
            TraceId = "trace_test",
            Scope = new AtomicTaskScope
            {
                Root = "D:/workspace/project",
                Channel = "line",
                UserId = "user_test"
            },
            Template = Template("doc_gen", "generate", "document", "draft", "artifact_document_generate"),
            ArgsJson = """{"draft":{"draft_id":"draft_1"},"profile":{"user_id":"user_test"}}"""
        });

        using var payload = JsonDocument.Parse(result.AtomicSteps.Single().Payload);
        var args = payload.RootElement.GetProperty("args");
        args.GetProperty("root").GetString().Should().Be("D:/workspace/project");
        args.GetProperty("draft").GetProperty("draft_id").GetString().Should().Be("draft_1");
        args.GetProperty("profile").GetProperty("user_id").GetString().Should().Be("user_test");
    }

    private static AtomicIntentTemplate[] Templates() =>
    [
        Template("doc_gen", "generate", "document", "draft", "artifact_document_generate"),
        Template("code_gen", "generate", "code", "deliverable", "artifact_code_generate"),
        Template("system_scaffold", "scaffold", "system", "project", "artifact_system_scaffold_generate"),
        Template("site_rebuild", "rebuild", "site", "package", "artifact_site_rebuild_generate")
    ];

    private static AtomicIntentTemplate Template(
        string taskType,
        string behavior,
        string subject,
        string @object,
        string route) => new()
    {
        TaskType = taskType,
        Behavior = behavior,
        Subject = subject,
        Object = @object,
        Capability = new AtomicCapabilityRoute
        {
            CapabilityId = CapabilityIdForRoute(route),
            Route = route
        }
    };

    private static string CapabilityIdForRoute(string route) => route switch
    {
        "artifact_document_generate" => "artifact.document.generate",
        "artifact_code_generate" => "artifact.code.generate",
        "artifact_system_scaffold_generate" => "artifact.system_scaffold.generate",
        "artifact_site_rebuild_generate" => "artifact.site_rebuild.generate",
        _ => route
    };
}
