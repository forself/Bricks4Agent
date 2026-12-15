using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Broker.Services;
using BrokerCore.Contracts;
using BrokerCore.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Unit.Tests.Broker;

public sealed class MediaReleaseTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("media-gate-");
    private readonly IAuditService audit = Substitute.For<IAuditService>();
    private readonly IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection().Build();
    private readonly MediaProposal proposal = new("紅色帆船", "平靜的湖面", "向右航行");

    public void Dispose() => root.Delete(recursive: true);

    private static async Task<MediaReview?> Bind(string description, int count = 4, bool swap = false)
    {
        using var input = new MemoryStream("reviewed source"u8.ToArray());
        return await MediaReview.BindAsync("video", new JsonObject
        {
            ["model"] = "test-reviewer", ["description"] = description, ["frame_count"] = count,
            ["source_sha256"] = swap ? new string('0', 64) : Convert.ToHexString(SHA256.HashData(input))
        }, input, default);
    }

    private async Task<ReleaseCandidate> Video(string description)
    {
        var path = Path.Combine(root.FullName, "video.mp4");
        await File.WriteAllBytesAsync(path, "0000ftypisom000000000000"u8.ToArray());
        return new("task", "video", proposal.Prompt, "video.mp4", path, RequestedSeconds: 3,
            Measurements: "片長：3 秒\n解析度：640 × 360", Proposal: proposal, Review: await Bind(description));
    }

    [Theory]
    [InlineData("一艘紅色的帆船", "平靜的湖面和群山", "往右航行", "matched")]
    [InlineData("A red sailboat", "a calm lake", "sails rightward", "matched")]
    [InlineData("紅色帆船", "平靜湖面", "未辨識", "similarity_below_threshold")]
    [InlineData("紅色汽車", "寧靜湖泊", "向右行駛", "similarity_below_threshold")]
    [InlineData("沒有紅色帆船", "平靜湖面", "向右航行", "content_conflict")]
    [InlineData("藍色帆船", "紅色天空與平靜湖面", "向右航行", "content_conflict")]
    [InlineData("紅色帆船", "平靜湖面", "向左航行", "similarity_below_threshold")]
    [InlineData("平靜湖面", "紅色帆船", "向右航行", "similarity_below_threshold")]
    public async Task OnlyObservedTermsCount(string subject, string scene, string action, string code)
    {
        var gate = new SemanticReleaseGate(audit, NullLogger<SemanticReleaseGate>.Instance, config);
        var caption = new MediaObservation(subject, scene, action).Description;
        var candidate = await Video(caption);
        var result = await gate.CheckAsync(candidate, default);
        Assert.Equal(code, result.Code);
        Assert.Equal(code == "matched", result.Allowed);
        Assert.Equal(result, await gate.CheckAsync(candidate, default));
        var details = audit.ReceivedCalls().Select(c => (string)c.GetArguments()[6]!).Distinct().Single();
        var media = JsonSerializer.Deserialize<JsonElement>(details).GetProperty("media");
        Assert.Equal(3, media.GetProperty("fields").GetArrayLength());
        Assert.Equal(80, media.GetProperty("threshold").GetInt32());
        Assert.DoesNotContain(caption, details);
        Assert.DoesNotContain("test-reviewer", details);
    }

    [Fact]
    public void SubjectiveModifiersDoNotBecomeRequirementsOrEarnPoints()
    {
        Assert.False(MediaSimilarity.HasEvidenceTerms("很美、療癒、浪漫"));
        var p = new MediaProposal("療癒的紅色帆船", "很美的湖面", null);
        Assert.Contains("療癒", p.Prompt);
        Assert.All(MediaSimilarity.Compare(p, new("一艘紅色帆船", "湖面上", "不適用")), f => Assert.Equal(100, f.Percent));
        Assert.All(MediaSimilarity.Compare(p, new("很美", "療癒", "不適用")), f => Assert.Equal(0, f.Percent));
    }

    [Fact]
    public async Task ThresholdIsInclusiveAndCannotBeSetByWorker()
    {
        var gate = new SemanticReleaseGate(audit, NullLogger<SemanticReleaseGate>.Instance, config);
        var p = proposal with { Scene = "清晨平靜湖面天空陽光" };
        var candidate = (await Video("主體：紅色帆船\n場景：清晨平靜湖面天空\n動作：向右航行")) with
            { Proposal = p, Requirement = p.Prompt };
        Assert.True((await gate.CheckAsync(candidate, default)).Allowed);
        config["LineMedia:MinimumSimilarityPercent"] = "81";
        Assert.Equal("similarity_below_threshold", (await gate.CheckAsync(candidate, default)).Code);
        config["LineMedia:MinimumSimilarityPercent"] = "0";
        Assert.Equal("invalid_threshold", (await gate.CheckAsync(candidate, default)).Code);
    }

    [Fact]
    public async Task MissingReviewOrChangedContractDoesNotPassEvenWithMatchingBytes()
    {
        var gate = new SemanticReleaseGate(audit, NullLogger<SemanticReleaseGate>.Instance);
        const string text = "主體：紅色帆船\n場景：平靜湖面\n動作：向右航行";
        var good = await Video(text);
        Assert.True((await gate.CheckAsync(good, default)).Allowed);
        Assert.Null(await Bind(text, swap: true));
        Assert.Null(await Bind(text, count: 1));
        Assert.Null(await Bind(proposal.Prompt));
        Assert.Null(await Bind(text + "\n分數：100"));
        Assert.Null(await Bind("場景：平靜湖面\n主體：紅色帆船\n動作：向右航行"));
        Assert.Null(await Bind("主體：紅色帆船\n場景：平靜湖面\n動作：不適用"));
        Assert.Null(await Bind(" "));
        Assert.Equal("review_required", (await gate.CheckAsync(good with { Review = null }, default)).Code);
        Assert.Equal("proposal_required", (await gate.CheckAsync(good with { Proposal = null }, default)).Code);
        Assert.Equal("proposal_required", (await gate.CheckAsync(good with { Requirement = "隨便拍" }, default)).Code);
        Assert.Equal("value_mismatch", (await gate.CheckAsync(good with { RequestedSeconds = 4 }, default)).Code);
        Assert.False((await gate.CheckAsync(good with { FileName = "not-video.jpg" }, default)).Allowed);
        Assert.False((await gate.CheckAsync(good with { Measurements = null }, default)).Allowed);
    }
}
