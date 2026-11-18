using Broker.Services.Atomic;
using BrokerCore.Models;

namespace Unit.Tests.Broker;

public class HighLevelAtomicTaskChainGateTests
{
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
