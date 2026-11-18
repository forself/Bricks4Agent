using Broker.Services.Atomic;
using Broker.Services;
using System.Text.Json;
using BrokerCore.Models;
using BrokerCore.Services;

namespace Unit.Tests.Broker;

public class HighLevelAtomicTaskChainGateTests
{
    [Theory]
    [InlineData("owner", true)]
    [InlineData("admin", false)]
    [InlineData("dual", false)]
    [InlineData("other-owner", false)]
    [InlineData("other-session", false)]
    [InlineData("other-task", false)]
    [InlineData("other-capability", false)]
    [InlineData("multiple-nodes", false)]
    public async Task ConfirmedDraft_OnlyApprovesItsOwnSingleUserOperation(string scenario, bool expected)
    {
        var broker = Substitute.For<IBrokerService>();
        var plans = Substitute.For<IPlanService>();
        var plan = new Plan { PlanId = "plan", TaskId = "task", State = PlanState.Paused };
        var node = new PlanNode { NodeId = "node", PlanId = "plan", RequestId = "request", CapabilityId = "cap", State = NodeState.WaitingApproval };
        plans.GetNodes("plan").Returns(scenario == "multiple-nodes" ? [node, node] : [node]);
        var approval = new ApprovalRequest
        {
            ApprovalId = "approval", RequestId = "request", TaskId = scenario == "other-task" ? "other" : "task",
            SessionId = scenario == "other-session" ? "other" : "session",
            CapabilityId = scenario == "other-capability" ? "other" : "cap",
            ApproverTier = scenario == "admin" ? ApproverTier.Admin : ApproverTier.User,
            RequiredApprovalCount = scenario == "dual" ? 2 : 1,
            OwnerPrincipalId = scenario == "other-owner" ? "other" : "owner"
        };
        broker.ListPendingApprovalsForApprover("owner", false).Returns(new[] { approval });
        broker.ApproveExecutionAsync("approval", "owner", Arg.Any<string>(), false)
            .Returns(new ExecutionRequest { RequestId = "request", ExecutionState = ExecutionState.Succeeded });

        await HighLevelAtomicTaskChainGate.CompleteConfirmedUserApprovalAsync(broker, plans, plan, "owner", "session", CancellationToken.None);

        await broker.Received(expected ? 1 : 0).ApproveExecutionAsync("approval", "owner", Arg.Any<string>(), false);
        plans.Received(expected ? 1 : 0).UpdatePlanState("plan", PlanState.Completed);
        plans.Received(expected ? 1 : 0).UpdateNodeState("node", NodeState.Succeeded, "request");
    }

    [Fact]
    public async Task VerifyPreDispatchAsync_InvalidJson_DeniesWithoutNetwork()
    {
        var client = new FakeAtomicVerificationClient("not json");
        var verifier = new AtomicTaskChainVerifier(client);

        var result = await verifier.VerifyPreDispatchAsync(new AtomicTaskChainVerificationRequest
        {
            ChainId = "chain_test",
            Proposition = "generate document draft",
            Purpose = "Create a draft for the user.",
            Evidence = "deterministic route artifact_document_generate"
        });

        result.Phase.Should().Be(AtomicVerificationPhase.Pre);
        result.Decision.Should().Be(AtomicVerificationDecision.Deny);
        result.Score.Should().BeNull();
        result.ModelName.Should().Be("fake-model");
        result.RawResponseOrReason.Should().Contain("Invalid verifier JSON");
        client.CallCount.Should().Be(1);
    }

    [Theory]
    [InlineData("""{"decision":"allow","score":0.49,"evidence_digest":"digest","reason":"weak"}""", "score")]
    [InlineData("""{"decision":"allow","score":0.92,"evidence_digest":"digest","reason":"scope","overreach":true}""", "overreach")]
    [InlineData("""{"decision":"allow","score":0.92,"evidence_digest":"digest","reason":"purpose","missing_purpose":true}""", "purpose")]
    public async Task VerifyPreDispatchAsync_RiskyPreconditions_Deny(string responseJson, string reasonFragment)
    {
        var verifier = new AtomicTaskChainVerifier(new FakeAtomicVerificationClient(responseJson));

        var result = await verifier.VerifyPreDispatchAsync(new AtomicTaskChainVerificationRequest
        {
            ChainId = "chain_test",
            Proposition = "generate document draft",
            Purpose = "Create a draft for the user.",
            Evidence = "deterministic route artifact_document_generate"
        });

        result.Decision.Should().Be(AtomicVerificationDecision.Deny);
        result.RawResponseOrReason.Should().ContainEquivalentOf(reasonFragment);
    }

    [Fact]
    public async Task VerifyPreDispatchAsync_ValidSupportedJson_AllowsWithPersistableShape()
    {
        var verifier = new AtomicTaskChainVerifier(new FakeAtomicVerificationClient(
            """{"decision":"allow","score":0.91,"evidence_digest":"sha256:test","reason":"supported by deterministic route"}"""));

        var result = await verifier.VerifyPreDispatchAsync(new AtomicTaskChainVerificationRequest
        {
            ChainId = "chain_test",
            Proposition = "generate document draft",
            Purpose = "Create a draft for the user.",
            Evidence = "deterministic route artifact_document_generate"
        });

        result.Phase.Should().Be(AtomicVerificationPhase.Pre);
        result.Decision.Should().Be(AtomicVerificationDecision.Allow);
        result.Score.Should().Be(0.91);
        result.ModelName.Should().Be("fake-model");
        result.EvidenceDigest.Should().Be("sha256:test");
        result.RawResponseOrReason.Should().Contain("supported");
    }

    [Fact]
    public async Task VerifyPostCompletionAsync_UnsupportedFinalClaims_Deny()
    {
        var verifier = new AtomicTaskChainVerifier(new FakeAtomicVerificationClient(
            """{"decision":"allow","score":0.94,"evidence_digest":"sha256:final","reason":"unsupported","unsupported_claims":["published to production"]}"""));

        var result = await verifier.VerifyPostCompletionAsync(new AtomicTaskChainVerificationRequest
        {
            ChainId = "chain_test",
            Proposition = "generate document draft",
            Purpose = "Create a draft for the user.",
            Evidence = "artifact file path only"
        });

        result.Phase.Should().Be(AtomicVerificationPhase.Post);
        result.Decision.Should().Be(AtomicVerificationDecision.Deny);
        result.RawResponseOrReason.Should().ContainEquivalentOf("unsupported");
    }

    [Fact]
    public void ComposeFinalResponse_DeniedPostVerification_ReturnsFailureTextWithoutSuccessClaim()
    {
        var composer = new AtomicTaskChainResponseComposer();
        var result = AtomicTaskChainVerificationResult.Denied(
            AtomicVerificationPhase.Post,
            "fake-model",
            "sha256:final",
            "Unsupported final response claims: published to production",
            0.94);

        var text = composer.ComposeFinalResponse(result);

        text.Should().Contain("could not release");
        text.Should().Contain("sha256:final");
        text.Should().NotContainEquivalentOf("success");
        text.Should().NotContainEquivalentOf("completed successfully");
    }

    [Fact]
    public void ComposeFinalResponse_AllowedPostVerification_ReturnsEvidenceBackedReleaseText()
    {
        var composer = new AtomicTaskChainResponseComposer();
        var result = AtomicTaskChainVerificationResult.Allowed(
            AtomicVerificationPhase.Post,
            "fake-model",
            "sha256:final",
            "Artifact file path is present and matches requested draft.",
            0.93);

        var text = composer.ComposeFinalResponse(result);

        text.Should().Contain("released");
        text.Should().Contain("sha256:final");
        text.Should().Contain("Artifact file path");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ArtifactReply_CodeResult_PreservesProjectFolderWithoutHostPath(bool snakeCase)
    {
        var root = Path.Combine(Path.GetTempPath(), "private-projects", "proj1");
        var result = new HighLevelCodeArtifactResult
        {
            Success = true,
            ProjectRoot = root,
            EntryFileName = "index.html",
            EntryFilePath = Path.Combine(root, "index.html")
        };
        var payload = JsonSerializer.Serialize(result, new JsonSerializerOptions
        {
            PropertyNamingPolicy = snakeCase ? JsonNamingPolicy.SnakeCaseLower : null
        });

        var reply = HighLevelAtomicTaskChainGate.TryBuildArtifactReply([payload])!.Reply;

        reply.Should().Contain("project_folder: proj1").And.Contain("entry_file: index.html");
        reply.Should().NotContain(root).And.NotContain("private-projects");
    }

    [Theory]
    [InlineData("code")]
    [InlineData("document")]
    [InlineData("scaffold")]
    [InlineData("site")]
    public void ArtifactReply_FailedResult_DoesNotClaimGenerationSucceeded(string type)
    {
        object result = type switch
        {
            "code" => new HighLevelCodeArtifactResult { Success = false, Message = "generation failed" },
            "document" => new HighLevelDocumentArtifactResult { Success = false, Message = "generation failed" },
            "scaffold" => new HighLevelSystemScaffoldResult { Success = false, Message = "generation failed" },
            _ => new HighLevelSiteRebuildResult { Success = false, Message = "generation failed" }
        };
        var reply = HighLevelAtomicTaskChainGate.TryBuildArtifactReply([JsonSerializer.Serialize(result)])!.Reply;
        reply.Should().Contain("失敗").And.NotContain("已生成").And.NotContain("已重製");
    }

    private sealed class FakeAtomicVerificationClient : IAtomicVerificationClient
    {
        private readonly string _responseJson;

        public FakeAtomicVerificationClient(string responseJson)
        {
            _responseJson = responseJson;
        }

        public int CallCount { get; private set; }

        public Task<AtomicVerificationClientResponse> VerifyAsync(
            AtomicTaskChainVerificationPrompt prompt,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(new AtomicVerificationClientResponse("fake-model", _responseJson));
        }
    }
}
