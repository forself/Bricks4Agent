using Broker.Services;
using BrokerCore.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Unit.Tests.Broker;

public sealed class SemanticReleaseGateTests
{
    private const string Request = "表單 Orders：total(數字)、item(文字)；清單 Members：email(信箱)";

    [Theory]
    [InlineData("list Members:email(email); form Orders:item(text),total(number)", "matched")]
    [InlineData("表單 Orders：item(文字)；清單 Members：email(信箱)", "missing_requirement")]
    [InlineData("表單 Orders：item(文字)；清單 Members：email(信箱)、total(數字)", "missing_requirement")]
    [InlineData("表單 Orders：total(文字)、item(文字)；清單 Members：email(信箱)", "value_mismatch")]
    [InlineData("表單 Orders：total(數字)、item(文字)、extra(日期)；清單 Members：email(信箱)", "unexpected_capability")]
    public void ComparesByTypedAncestryNotKeywordOverlap(string actual, string expected)
    {
        var wanted = ReleaseRequirements.Compile("system_scaffold", "/建立 完整系統雛形 " + Request + " #Sales");
        var observed = ReleaseRequirements.Compile("system_scaffold", actual);
        var differences = SemanticReleaseGate.Compare(wanted, observed);
        Assert.Equal(expected, SemanticReleaseGate.Route(differences));
    }

    [Fact]
    public void UnknownUnprovenOrDuplicateInputsDoNotPass()
    {
        var nodes = ReleaseRequirements.Compile("system_scaffold", Request);
        var extra = ReleaseRequirements.Compile("system_scaffold", Request + "；同時提供自動扣款");
        Assert.Equal("contract_required", SemanticReleaseGate.Route(SemanticReleaseGate.Compare(extra, nodes)));
        Assert.Throws<InvalidDataException>(() => SemanticReleaseGate.Compare(nodes, [.. nodes, nodes[0]]));
        Assert.Equal("unknown_output", SemanticReleaseGate.Route([new("unexpected", "a", null, null)]));
        Assert.Equal("contract_required", SemanticReleaseGate.Route([]));
        var video = ReleaseRequirements.Compile("video", "3 秒影片：一艘紅色帆船");
        Assert.Equal("contract_required", SemanticReleaseGate.Route(SemanticReleaseGate.Compare(video,
            [new("duration_ms", "3000"), new("format", "mp4"), new("resolution", "384x256")])));
    }

    [Fact]
    public async Task RepeatableAndAuditedWithoutModelOrPlainText()
    {
        var audit = Substitute.For<IAuditService>();
        var gate = new SemanticReleaseGate(audit, NullLogger<SemanticReleaseGate>.Instance);
        var sample = new ReleaseCandidate("id", "doc_gen", "逐字：PrivateExample", "a.txt", Text: "PrivateExample");
        var first = await gate.CheckAsync(sample, default);
        Assert.True(first.Allowed);
        for (int i = 0; i < 20; i++) Assert.Equal(first, await gate.CheckAsync(sample, default));
        var details = audit.ReceivedCalls().Select(c => (string)c.GetArguments()[6]!).Distinct().Single();
        Assert.DoesNotContain("PrivateExample", details);
        Assert.Contains(first.Sha256, details);
        Assert.False((await gate.CheckAsync(sample with { Text = "changed" }, default)).Allowed);
        Assert.False((await gate.CheckAsync(sample with { ExpectedSha256 = new string('0', 64) }, default)).Allowed);
        await Assert.ThrowsAsync<OperationCanceledException>(() => gate.CheckAsync(sample, new CancellationToken(true)));
    }

    [Fact]
    public async Task AuditFailureStopsPublication()
    {
        var gate = new SemanticReleaseGate(null!, NullLogger<SemanticReleaseGate>.Instance);
        var result = await gate.CheckAsync(new("id", "doc_gen", "逐字：approved", "a.txt", Text: "approved"), default);
        Assert.False(result.Allowed);
        Assert.Equal("audit_unavailable", result.Code);
    }
}
