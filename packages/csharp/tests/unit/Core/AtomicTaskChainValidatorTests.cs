using BrokerCore.Services;

namespace Unit.Tests.Core;

public class AtomicTaskChainValidatorTests
{
    [Fact]
    public void Validate_CompilerDraftFromKnownTemplate_Accepts()
    {
        var draft = CompileDraft(Template("doc_gen", "generate", "document", "draft", "artifact_document_generate"));

        var result = new AtomicTaskChainValidator().Validate(draft);

        result.IsValid.Should().BeTrue();
        result.Errors.Should().BeEmpty();
    }

    [Fact]
    public void Validate_UnknownTaskType_Rejects()
    {
        var template = Template("rogue_task", "generate", "document", "draft", "artifact_document_generate");
        var draft = new AtomicTaskChainDraft
        {
            TaskType = template.TaskType,
            Scope = new AtomicTaskScope { Root = "D:/workspace/project" },
            Template = template,
            AtomicSteps =
            [
                new AtomicTaskStepDefinition
                {
                    StepId = "step_rogue",
                    Behavior = template.Behavior,
                    Subject = template.Subject,
                    Object = template.Object,
                    Capability = template.Capability,
                    PayloadRoute = template.Capability.Route,
                    Payload = """{"route":"artifact_document_generate","tool_name":"artifact_document_generate"}"""
                }
            ]
        };

        var result = new AtomicTaskChainValidator().Validate(draft);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(error => error.Contains("whitelist", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("doc_gen", "delete", "document", "draft")]
    [InlineData("doc_gen", "generate", "database", "draft")]
    [InlineData("doc_gen", "generate", "document", "secret")]
    public void Validate_UnknownWhitelistItem_Rejects(
        string taskType,
        string behavior,
        string subject,
        string @object)
    {
        var draft = CompileDraft(Template(taskType, behavior, subject, @object, "artifact_document_generate"));

        var result = new AtomicTaskChainValidator().Validate(draft);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(error => error.Contains("whitelist", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Validate_RouteMismatch_Rejects()
    {
        var draft = CompileDraft(Template("doc_gen", "generate", "document", "draft", "artifact_document_generate"));
        draft.AtomicSteps[0].PayloadRoute = "artifact_code_generate";

        var result = new AtomicTaskChainValidator().Validate(draft);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(error => error.Contains("route", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Validate_StepWhitelistMismatch_Rejects()
    {
        var draft = CompileDraft(Template("doc_gen", "generate", "document", "draft", "artifact_document_generate"));
        draft.AtomicSteps[0].Behavior = "delete";

        var result = new AtomicTaskChainValidator().Validate(draft);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(error => error.Contains("whitelist", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Validate_PayloadRouteMismatchRejectsEvenWhenToolNameMatches()
    {
        var draft = CompileDraft(Template("doc_gen", "generate", "document", "draft", "artifact_document_generate"));
        draft.AtomicSteps[0].Payload = """{"route":"artifact_code_generate","tool_name":"artifact_document_generate"}""";
        draft.PlanNodes[0].RequestPayload = draft.AtomicSteps[0].Payload;

        var result = new AtomicTaskChainValidator().Validate(draft);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(error => error.Contains("route", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Validate_MissingScopeRoot_Rejects()
    {
        var draft = CompileDraft(Template("doc_gen", "generate", "document", "draft", "artifact_document_generate"), root: "");

        var result = new AtomicTaskChainValidator().Validate(draft);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(error => error.Contains("scope", StringComparison.OrdinalIgnoreCase));
        result.Errors.Should().Contain(error => error.Contains("root", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Validate_CyclicDependencies_Rejects()
    {
        var draft = CompileDraft(Template("doc_gen", "generate", "document", "draft", "artifact_document_generate"));
        draft.PlanNodes.Add(new AtomicPlanNodeDraft
        {
            NodeId = "node_second",
            PlanId = draft.PlanId,
            Ordinal = 1,
            CapabilityId = "artifact.document.generate",
            Intent = "second",
            RequestPayload = draft.AtomicSteps[0].Payload
        });
        draft.PlanEdges.Add(new AtomicPlanEdgeDraft
        {
            EdgeId = "edge_1",
            PlanId = draft.PlanId,
            FromNodeId = draft.PlanNodes[0].NodeId,
            ToNodeId = "node_second",
            EdgeType = AtomicPlanEdgeType.ControlFlow
        });
        draft.PlanEdges.Add(new AtomicPlanEdgeDraft
        {
            EdgeId = "edge_2",
            PlanId = draft.PlanId,
            FromNodeId = "node_second",
            ToNodeId = draft.PlanNodes[0].NodeId,
            EdgeType = AtomicPlanEdgeType.ControlFlow
        });

        var result = new AtomicTaskChainValidator().Validate(draft);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(error => error.Contains("cyclic", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Validate_MissingCapability_Rejects()
    {
        var draft = CompileDraft(Template("doc_gen", "generate", "document", "draft", "artifact_document_generate"));
        draft.AtomicSteps[0].Capability = null!;

        var result = new AtomicTaskChainValidator().Validate(draft);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(error => error.Contains("capability", StringComparison.OrdinalIgnoreCase));
    }

    private static AtomicTaskChainDraft CompileDraft(AtomicIntentTemplate template, string root = "D:/workspace/project") =>
        new AtomicTaskChainCompiler().Compile(new AtomicTaskChainCompileRequest
        {
            TaskId = "task_test",
            PlanId = "plan_test",
            SessionId = "ses_test",
            PrincipalId = "principal_test",
            TraceId = "trace_test",
            Scope = new AtomicTaskScope
            {
                Root = root,
                Channel = "line",
                UserId = "user_test"
            },
            Template = template
        });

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
