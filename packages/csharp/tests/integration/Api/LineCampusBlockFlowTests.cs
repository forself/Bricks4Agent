using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Broker.Services;
using Integration.Tests.Fixtures;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Integration.Tests.Api;

public sealed class LineCampusBlockFlowTests(GovernedGenerationFixture host) : IClassFixture<GovernedGenerationFixture>
{
    [Theory]
    [InlineData("/街廓合成","確認將北商校區移入學勤路街廓？","街廓合成已完成")]
    [InlineData("/街景VR 國立臺灣博物館","確認生成地標 VR？","Lumiere 地標 VR 已完成")]
    [InlineData("/照片VR","確認使用這張照片生成 VR？","照片 VR 已完成")]
    public async Task BasicAccountCanConfirmAndDownloadOnlyItsOwnScene(string command,string confirmation,string completed)
    {
        var services=host.Services;
        services.GetRequiredService<IConfiguration>()["LineMedia:Enabled"]="true";
        var options=services.GetRequiredService<BrokerArtifactDownloadOptions>();
        options.SigningSecret=Guid.NewGuid().ToString("N");
        options.SidecarLastTunnelUrlPath=Path.Combine(host.OutputRoot,"test-endpoint.txt");
        await File.WriteAllTextAsync(options.SidecarLastTunnelUrlPath,"https://scene.test/webhook/line/");
        bool real=Environment.GetEnvironmentVariable("B4A_LUMIERE_SMOKE")=="1";
        if(real)host.Dispatcher.Worker=new InProcessGenerationWorker(host.OutputRoot);
        var workspace=services.GetRequiredService<HighLevelLineWorkspaceService>();
        var coordinator=services.GetRequiredService<HighLevelCoordinator>();
        async Task<string> Send(string id,string text){
            const string sample="iVBORw0KGgoAAAANSUhEUgAAAGAAAABICAIAAACGBWc0AAAA+ElEQVR4nO3ZwUkEQRBA0VpZMAIT2AzWi9kYx2agYAjezMMUNBAj8GYEzmegQWHfu85hmk9duuvw9PE1/O5m4xsCNRMUBAoCBYGCQEGgIFAQKAgUjrPT9/3dLHX7vy+DJigIFAQKAgWBgkBBoCBQECgIFAQKAgWBgkBBoCBQECgIFAQKAgWBgkBBoNV7sb91OS/eys3M8+fWYs4EBYHC8fX9YfZ4nMV2HeByXv37OoAJCgIFgYJAQaAgUBAoCBQECgIFgYJAQaAg0OoXxbeX01wTExQECgIFgYJAQaAgUBAoCBQECofTlV0d9jJBQaAgUBAoCBQEmm0/8IcQqTWcfNYAAAAASUVORK5CYII=";
            var image=real && text=="/照片VR"?Convert.ToBase64String(await File.ReadAllBytesAsync(Path.Combine(
                InProcessGenerationWorker.FindRepositoryRoot(),"..","Lumiere","demos","interior-reconstruction","reference-photo.png"))):sample;
            var r=await host.SendLineWorkerSignedAsync(HttpMethod.Post,"/api/v1/high-level/line/process",
                JsonSerializer.Serialize(new {user_id=id,message=text,photo=text=="/照片VR"?image:null}));
            r.SuccessFlag.Should().BeTrue(r.Body);
            var data = JsonNode.Parse(r.Body)!["data"]!;
            if (text == command && data["work_package_token"] is {} token)
            {
                data["reply"]!.GetValue<string>().Should().Contain("地標 VR 提案").And.Contain("尚未派工");
                return await Send(id, $"/工作包 {token.GetValue<string>()} confirm");
            }
            return data["reply"]!.GetValue<string>();
        }
        async Task<string> Bind(string id){
            string user="campus-"+Guid.NewGuid().ToString("N")[..16];
            using var reg=await host.Client.PostAsJsonAsync("/api/v1/portal/auth/register",new {user_id=user,password="test-only-local-credential",display_name="Campus test"});
            reg.EnsureSuccessStatusCode();
            var code=(await reg.Content.ReadFromJsonAsync<JsonObject>())!["data"]!["line_verification"]!["code"]!.GetValue<string>();
            await Send(id,$"/verify {user} {code}");
            var profile=workspace.GetUserProfile(user)!;
            profile.AccessTier.Should().Be(HighLevelAccessTier.Basic);profile.Permissions.AllowProduction.Should().BeFalse();
            return user;
        }
        async Task<HighLevelLineNotification> Notice(string id,string title){
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(50));
            while(true){
                var items=coordinator.ListPendingLineNotifications().Where(n=>n.UserId==id).ToList();
                items.Should().NotContain(n=>n.Title=="媒體未交付");
                if(items.FirstOrDefault(n=>n.Title==title) is {} n)return n;
                await Task.Delay(100,timeout.Token);
            }
        }
        string owner="U"+Guid.NewGuid().ToString("N"),other="U"+Guid.NewGuid().ToString("N");
        var before=host.Dispatcher.Dispatched.Count;
        (await Send(owner,command)).Should().Contain("register");
        var user=await Bind(owner);await Bind(other);
        (await Send(owner,command)).Should().Contain("已排隊");
        var pending=await Notice(owner,confirmation);
        (await Send(other,"/確認媒體 "+pending.Body)).Should().Contain("找不到屬於你");
        host.Dispatcher.Dispatched.Count.Should().Be(before);
        (await Send(owner,"/確認媒體 "+pending.Body)).Should().Contain("已確認");
        var done=await Notice(owner,completed);
        var uri=new Uri(done.Body.Split('\n')[^1]);
        uri.Host.Should().Be("scene.test");
        Assert.Contains("openExternalBrowser=1",uri.Query);
        using var probe=await host.Client.SendAsync(new HttpRequestMessage(HttpMethod.Head,uri.PathAndQuery));
        probe.EnsureSuccessStatusCode();
        Assert.True(probe.Content.Headers.ContentLength>0);
        Assert.Equal("attachment",probe.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Empty(await probe.Content.ReadAsByteArrayAsync());
        using var part=new HttpRequestMessage(HttpMethod.Get,uri.PathAndQuery);
        part.Headers.Range=new System.Net.Http.Headers.RangeHeaderValue(0,14);
        using var prefix=await host.Client.SendAsync(part);
        Assert.Equal(System.Net.HttpStatusCode.PartialContent,prefix.StatusCode);
        if(command=="/照片VR")Assert.Equal("PK",System.Text.Encoding.ASCII.GetString((await prefix.Content.ReadAsByteArrayAsync())[..2]));
        else Assert.Equal("<!doctype html>",await prefix.Content.ReadAsStringAsync());
        using var response=await host.Client.GetAsync(uri.PathAndQuery);
        response.EnsureSuccessStatusCode();
        string html;
        if(command=="/照片VR"){
            using var archive=new System.IO.Compression.ZipArchive(await response.Content.ReadAsStreamAsync());
            var entry=Assert.Single(archive.Entries);Assert.Equal("index.html",entry.FullName);
            using var reader=new StreamReader(entry.Open());html=await reader.ReadToEndAsync();
            Assert.Contains("台灣時間",done.Body);Assert.Empty(Directory.GetFiles(host.OutputRoot,"photo.input",SearchOption.AllDirectories));
        }else html=await response.Content.ReadAsStringAsync();
        html.Should().StartWith("<!doctype html>");
        if(real){Assert.True(html.Length>32*1024*1024);Assert.Contains(command switch {"/街廓合成"=>"學勤路 × 北商校區","/照片VR"=>"我的照片 VR",_=>"國立臺灣博物館"},html);
            Assert.Contains(command switch {"/街廓合成"=>"ntub-portal","/照片VR"=>"semantic-volume-v1",_=>"street-map-building"},html);}
        workspace.GetUserProfile(user)!.Permissions.AllowProduction.Should().BeFalse();
        host.Dispatcher.Dispatched.Count(r=>r.CapabilityId=="generation.scaffold.generate"&&r.Scope.Contains("lumiere-")).Should().Be(before+1);
    }
}
