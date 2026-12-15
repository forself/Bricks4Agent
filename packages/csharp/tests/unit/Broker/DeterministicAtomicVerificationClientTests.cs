using System.Text.Json;
using Broker.Services.Atomic;
using BrokerCore.Models;
using BrokerCore.Services;

namespace Unit.Tests.Broker;

public sealed class DeterministicAtomicVerificationClientTests
{
    private readonly AtomicIntentOntologyProvider _ontology = new();

    private AtomicEvidence Evidence(string kind = "doc_gen")
    {
        var template = _ontology.GetOntology().FindTemplate(kind)!;
        var root = Path.GetTempPath();
        var draft = new
        {
            draft_id = "d", original_message = "Create a report", summary = "Report", task_type = kind,
            user_id = "u", channel = "line", managed_paths = new { user_root = root }
        };
        var compiled = new AtomicTaskChainCompiler().Compile(new AtomicTaskChainCompileRequest
        {
            Template = template,
            Scope = new AtomicTaskScope { Root = root, Channel = "line", UserId = "u" },
            ArgsJson = JsonSerializer.Serialize(new { draft, profile = new { channel = "line", user_id = "u" } })
        });
        return new AtomicEvidence(kind, template.Capability.CapabilityId, template.Capability.Route, root,
            "line:u", true, JsonSerializer.SerializeToElement(draft), compiled.AtomicSteps.Single().Payload);
    }

    private Task<AtomicTaskChainVerificationResult> Verify(AtomicEvidence evidence, bool post = false, string purpose = "Report")
    {
        var verifier = new AtomicTaskChainVerifier(new DeterministicAtomicVerificationClient(_ontology));
        var request = new AtomicTaskChainVerificationRequest
        {
            ChainId = "chain", Proposition = _ontology.GetOntology().FindTemplate(evidence.TaskType)!.Proposition,
            Purpose = purpose, Evidence = JsonSerializer.Serialize(evidence)
        };
        return post ? verifier.VerifyPostCompletionAsync(request) : verifier.VerifyPreDispatchAsync(request);
    }

    [Theory]
    [InlineData("doc_gen")]
    [InlineData("code_gen")]
    [InlineData("system_scaffold")]
    [InlineData("site_rebuild")]
    public async Task ConfirmedSingleOntologyRoute_HasStableDigestAndNoScore(string kind)
    {
        var evidence = Evidence(kind);
        var first = await Verify(evidence);
        first.Decision.Should().Be(AtomicVerificationDecision.Allow);
        first.Score.Should().BeNull();
        first.EvidenceDigest.Should().StartWith("sha256:").And.Be((await Verify(evidence)).EvidenceDigest);
    }

    [Fact]
    public async Task Pre_RejectsInconsistentOrMissingEvidence()
    {
        var e = Evidence();
        foreach (var invalid in new[] { e with { Confirmed = false }, e with { Principal = "line:other" },
            e with { Route = "artifact_code_generate" }, e with { Payload = "{}" }, e with { Payload = "broken" },
            e with { Draft = JsonSerializer.SerializeToElement(new { original_message = "other" }) } })
            (await Verify(invalid)).Decision.Should().Be(AtomicVerificationDecision.Deny);
        (await Verify(e, purpose: "different")).Decision.Should().Be(AtomicVerificationDecision.Deny);
        (await Verify(e, post: true)).Decision.Should().Be(AtomicVerificationDecision.Deny);
    }

    [Theory]
    [InlineData("ok", true)]
    [InlineData("execution", false)]
    [InlineData("generation", false)]
    [InlineData("delivery", false)]
    [InlineData("partial", false)]
    [InlineData("recipient", false)]
    [InlineData("draft", false)]
    [InlineData("missing", false)]
    public async Task Post_RequiresSuccessfulExecutionAndMatchingReceipt(string scenario, bool allowed)
    {
        var result = JsonSerializer.Serialize(new
        {
            Success = scenario != "generation", Content = "Report", Format = "txt", FileName = "report.txt",
            Delivery = new
            {
                Success = scenario != "delivery", OverallStatus = scenario == "partial" ? "partial" : "completed",
                UserId = "u", FileName = "report.txt", FilePath = "/reports/report.txt",
                Notification = new { NotificationId = "n", UserId = "u" },
                Artifact = new
                {
                    Success = true, OverallStatus = "completed", ArtifactId = "a", RelatedTaskType = "doc_gen",
                    RelatedDraftId = scenario == "draft" ? "other" : "d", Channel = "line",
                    UserId = scenario == "recipient" ? "other" : "u", NotificationId = "n",
                    FileName = "report.txt", FilePath = "/reports/report.txt"
                }
            }
        });
        var completion = new AtomicCompletion("p", "t", "r",
            scenario == "execution" ? ExecutionState.Failed : ExecutionState.Succeeded,
            scenario == "missing" ? """{"Success":true}""" : result);
        var verification = await Verify(Evidence() with { Completion = completion }, post: true);
        verification.Decision.Should().Be(allowed ? AtomicVerificationDecision.Allow : AtomicVerificationDecision.Deny);
    }
}
