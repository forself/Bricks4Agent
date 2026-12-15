using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Broker.Services;
using BrokerCore.Contracts;
using BrokerCore.Services;
using Integration.Tests.Fixtures;
using MediaProposalWorker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Integration.Tests.Api;

public sealed class ProposalFixture : BrokerAuthorizationFixture
{
    public ProposalFixture() : base(true, services =>
        services.AddSingleton<IExecutionDispatcher, MediaDispatcher>(),
        new Dictionary<string, string?> { ["LineMedia:Enabled"] = "true" }) { }

    public sealed class MediaDispatcher : IExecutionDispatcher
    {
        public ConcurrentQueue<ApprovedRequest> Calls { get; } = new();
        public string? Status { get; set; }
        public string Tag { get; } = Guid.NewGuid().ToString("N");
        public async Task<ExecutionResult> DispatchAsync(ApprovedRequest r)
        {
            Calls.Enqueue(r);
            if (r.CapabilityId == "media.propose")
            {
                var result = await new MediaProposalHandler().ExecuteAsync(r.RequestId, r.Route, r.Payload, r.Scope, default);
                return result.Success ? ExecutionResult.Ok(r.RequestId, result.ResultPayload!) :
                    ExecutionResult.Fail(r.RequestId, result.Error!);
            }
            if (Status != null && r.CapabilityId == "media.generate")
                return ExecutionResult.Ok(r.RequestId, JsonSerializer.Serialize(new { job_id = $"{Guid.NewGuid():N}.{Tag}" }));
            if (Status != null && r.CapabilityId == "media.status") return ExecutionResult.Ok(r.RequestId, Status);
            return ExecutionResult.Fail(r.RequestId, "Test stops after dispatch.");
        }
    }
}

public sealed class LineMediaProposalTests(ProposalFixture host) : IClassFixture<ProposalFixture>
{
    private ProposalFixture.MediaDispatcher Worker =>
        (ProposalFixture.MediaDispatcher)host.Services.GetRequiredService<IExecutionDispatcher>();
    private HighLevelCoordinator Coordinator => host.Services.GetRequiredService<HighLevelCoordinator>();

    private async Task<string> Send(string id, string text)
        => (await Post(id, text))["reply"]!.GetValue<string>();

    private async Task<string> ConfirmPackage(string id, string text)
    {
        var before = Worker.Calls.Count;
        var preview = await Post(id, text);
        Assert.Equal(before, Worker.Calls.Count);
        Assert.Contains("尚未派工", preview["reply"]!.GetValue<string>());
        var token = preview["work_package_token"]!.GetValue<string>();
        return await Send(id, $"/工作包 {token} confirm");
    }

    private async Task<JsonNode> Post(string id, string text)
    {
        var result = await host.SendLineWorkerSignedAsync(HttpMethod.Post, "/api/v1/high-level/line/process",
            JsonSerializer.Serialize(new { user_id = id, message = text }));
        Assert.True(result.SuccessFlag, result.Body);
        return JsonNode.Parse(result.Body)!["data"]!;
    }

    private async Task<string> Bind()
    {
        var id = "U" + Guid.NewGuid().ToString("N");
        string user = "proposal-" + Guid.NewGuid().ToString("N")[..14];
        using var reg = await host.Client.PostAsJsonAsync("/api/v1/portal/auth/register",
            new { user_id = user, password = "proposal-test-only", display_name = "Test" });
        reg.EnsureSuccessStatusCode();
        var code = (await reg.Content.ReadFromJsonAsync<JsonObject>())!["data"]!["line_verification"]!["code"]!.GetValue<string>();
        await Send(id, $"/verify {user} {code}");
        return id;
    }

    private HighLevelLineNotification Card(string id, string type)
    {
        var notice = Assert.Single(Coordinator.ListPendingLineNotifications(100), n => n.UserId == id);
        Assert.Equal(type, notice.MediaType);
        Coordinator.CompleteLineNotification(notice.NotificationId, "sent");
        return notice;
    }

    [Fact]
    public async Task NaturalLanguageVideoCannotStartAProposalBeforeApproval()
    {
        var id = await Bind();
        var before = Worker.Calls.Count;
        var preview = await Post(id, "製作一段 5 秒的短片 紅色帆船，平靜湖面，向右航行");
        Assert.Contains("短片提案（5 秒）：紅色帆船，平靜湖面，向右航行", preview["reply"]!.GetValue<string>());
        Assert.Equal(before, Worker.Calls.Count);
        var token = preview["work_package_token"]!.GetValue<string>();
        Assert.Contains("核對", await Send(id, $"/工作包 {token} confirm"));
        Assert.Contains("片長：5 秒", Card(id, "media_proposal_video").Title);
        Assert.Contains("失效", await Send(id, $"/工作包 {token} confirm"));
        Assert.Equal("media.propose", Assert.Single(Worker.Calls.Skip(before)).CapabilityId);
    }

    [Fact]
    public async Task VagueBriefRequiresClarificationAndOnlyLatestOwnerConfirmationCanDispatch()
    {
        Worker.Status = null;
        var id = await Bind();
        var other = await Bind();
        var before = Worker.Calls.Count;
        var reply = await ConfirmPackage(id, "/影片 3 好看一點");
        Assert.Contains("補充", reply);
        var ask = Card(id, "media_question_subject");
        Assert.Contains("補齊", await Send(id, $"/媒體提案 {ask.Body} confirm"));
        await ConfirmPackage(id, $"/媒體提案 {ask.Body} subject 藍色帆船");
        var scene = Card(id, "media_question_scene");
        await ConfirmPackage(id, $"/媒體提案 {scene.Body} scene 平靜湖面");
        var action = Card(id, "media_question_action");
        await ConfirmPackage(id, $"/媒體提案 {action.Body} action 向右航行");
        var first = Card(id, "media_proposal_video");
        Assert.Equal("短片提案\n片長：3 秒\n主體：藍色帆船\n場景：平靜湖面\n動作：向右航行\n確認後依此版生成與驗收。「療癒」等感受詞僅供生成參考。", first.Title);
        await ConfirmPackage(id, $"/媒體提案 {first.Body} subject 紅色帆船");
        var final = Card(id, "media_proposal_video");
        Assert.Contains("紅色帆船", final.Title);
        Assert.NotEqual(first.Body, final.Body);
        Assert.Contains("失效", await Send(id, $"/媒體提案 {first.Body} confirm"));
        Assert.Contains("失效", await Send(other, $"/媒體提案 {final.Body} confirm"));
        Assert.All(Worker.Calls.Skip(before), c => Assert.Equal("media.propose", c.CapabilityId));
        Assert.Contains("已確認", await Send(id, $"/媒體提案 {final.Body} confirm"));
        Assert.DoesNotContain("已確認", await Send(id, $"/媒體提案 {final.Body} confirm"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!Coordinator.ListPendingLineNotifications().Any(n => n.UserId == id && n.Title == "媒體未交付"))
            await Task.Delay(50, timeout.Token);
        var dispatched = Assert.Single(Worker.Calls.Skip(before), c => c.CapabilityId == "media.generate");
        var args = JsonNode.Parse(dispatched.Payload)!["args"]!;
        Assert.Equal("紅色帆船，平靜湖面，向右航行", args["prompt"]!.GetValue<string>());
        Assert.Equal(3, args["seconds"]!.GetValue<int>());
    }

    [Fact]
    public async Task ImageCanBeCancelledWithoutStartingGeneration()
    {
        var id = await Bind();
        var before = Worker.Calls.Count;
        Assert.Contains("核對", await ConfirmPackage(id, "/圖片 紅色帆船，湖面"));
        var card = Card(id, "media_proposal_image");
        Assert.Contains("片長：不適用\n主體：紅色帆船\n場景：湖面\n動作：不適用", card.Title);
        Assert.Contains("取消", await Send(id, $"/媒體提案 {card.Body} cancel"));
        Assert.Contains("失效", await Send(id, $"/媒體提案 {card.Body} confirm"));
        Assert.Equal("media.propose", Assert.Single(Worker.Calls.Skip(before)).CapabilityId);
    }

    private sealed class FfmpegTheoryAttribute : TheoryAttribute
    {
        public FfmpegTheoryAttribute()
        {
            if (!File.Exists(Environment.GetEnvironmentVariable("B4A_MEDIA_FFMPEG"))) Skip = "Set B4A_MEDIA_FFMPEG to a local ffmpeg binary.";
        }
    }

    [FfmpegTheory]
    [InlineData(false, true, 1)]
    [InlineData(true, true, 72)]
    [InlineData(true, false, 72)]
    [InlineData(true, true, 48)]
    public async Task RealConversionAndGateWithFixtureReview(bool video, bool matches, int frames)
    {
        var temp = Directory.CreateTempSubdirectory("media-release-");
        try
        {
            var config = host.Services.GetRequiredService<IConfiguration>();
            var ffmpeg = Environment.GetEnvironmentVariable("B4A_MEDIA_FFMPEG")!;
            config["LineMedia:Ffmpeg"] = ffmpeg;
            config["LineMedia:OutputRoot"] = temp.FullName;
            var options = host.Services.GetRequiredService<BrokerArtifactDownloadOptions>();
            options.SigningSecret = Guid.NewGuid().ToString("N");
            options.SidecarLastTunnelUrlPath = Path.Combine(temp.FullName, "endpoint.txt");
            await File.WriteAllTextAsync(options.SidecarLastTunnelUrlPath, "https://media.test/webhook/line/");
            temp.CreateSubdirectory("b4a");
            var rel = "b4a/" + Worker.Tag + "_00001_." + (video ? "webm" : "png");
            var source = Path.Combine(temp.FullName, rel);
            var psi = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in new[] { "-nostdin", "-loglevel", "error", "-f", "lavfi", "-i",
                "color=c=blue:s=384x256:r=24:d=3[bg];color=c=red:s=64x64:r=24:d=3[fg];[bg][fg]overlay=x=t*60:y=96",
                "-frames:v", frames.ToString(System.Globalization.CultureInfo.InvariantCulture), source }) psi.ArgumentList.Add(arg);
            using var process = Process.Start(psi)!;
            await process.WaitForExitAsync();
            Assert.Equal(0, process.ExitCode);
            Worker.Status = JsonSerializer.Serialize(new
            {
                status = "completed", artifact = rel, generation_ms = 1234,
                review = new { model = "test-vision", description = matches
                    ? new MediaObservation("紅色方塊", "藍色背景", video ? "向右移動" : "不適用").Description
                    : new MediaObservation("白色帆船", "湖面", "航行").Description, frame_count = video ? 4 : 1,
                    source_sha256 = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(source))) }
            });
            var id = await Bind();
            var type = video ? "video" : "image";
            Assert.Contains("核對", await ConfirmPackage(id, video ? "/影片 3 紅色方塊，藍色背景，向右移動" : "/圖片 紅色方塊，藍色背景"));
            var card = Card(id, "media_proposal_" + type);
            Assert.Contains("已確認", await Send(id, $"/媒體提案 {card.Body} confirm"));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            while (!Coordinator.ListPendingLineNotifications().Any(n => n.UserId == id))
                await Task.Delay(100, timeout.Token);
            var result = Assert.Single(Coordinator.ListPendingLineNotifications(), n => n.UserId == id);
            if (!matches || video && frames != 72)
            {
                Assert.Contains(!matches ? "提案不符" : "未通過發布前檢核", result.Body);
                Assert.Null(result.ContentUrl);
                return;
            }
            Assert.Equal(type, result.MediaType);
            Assert.Equal(3, result.Body.Split('\n').Length);
            if (video) Assert.Contains("片長：3 秒", result.Body);
            else Assert.Contains("片長：不適用", result.Body);
            using var download = await host.Client.GetAsync(new Uri(result.ContentUrl!).PathAndQuery);
            download.EnsureSuccessStatusCode();
            Assert.True((await download.Content.ReadAsByteArrayAsync()).Length > 100);
        }
        finally { Worker.Status = null; temp.Delete(recursive: true); }
    }
}
