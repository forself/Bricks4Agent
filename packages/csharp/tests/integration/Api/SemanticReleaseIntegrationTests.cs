using System.IO.Compression;
using System.Text.Json;
using Broker.Services;
using Broker.Services.Atomic;
using BrokerCore.Services;
using Integration.Tests.Fixtures;
using Microsoft.Extensions.DependencyInjection;

namespace Integration.Tests.Api;

public sealed class SemanticReleaseIntegrationTests(BrokerAuthorizationFixture host) : IClassFixture<BrokerAuthorizationFixture>
{
    [Fact]
    public async Task BrokerWithoutModelsComparesActualZipAndPersistsTheBranch()
    {
        var gate = host.Services.GetRequiredService<ISemanticReleaseGate>();
        Assert.IsType<SemanticReleaseGate>(gate);
        Assert.IsType<DeterministicAtomicVerificationClient>(host.Services.GetRequiredService<IAtomicVerificationClient>());
        Assert.False(host.Services.GetRequiredService<ILlmProxyService>().IsEnabled);
        var temp = Directory.CreateTempSubdirectory("release-integration-");
        try
        {
            var path = Path.Combine(temp.FullName, "site.zip");
            var shell = Path.Combine(InProcessGenerationWorker.FindRepositoryRoot(), "templates", "definition-site");
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                foreach (var name in new[] { "index.html", "boot.js" })
                    zip.CreateEntryFromFile(Path.Combine(shell, name), "site/" + name);
                void Add(string file, string body)
                {
                    using var writer = new StreamWriter(zip.CreateEntry("site/" + file).Open());
                    writer.Write(body);
                }
                Add("site.json", """{"format":"definition-site-v1","pages":["orders","members"]}""");
                Add("definitions/orders.json", """{"name":"Orders","type":"form","fields":[{"name":"total","type":"number","label":"金額"}]}""");
                Add("definitions/members.json", """{"name":"Members","type":"list","fields":[{"name":"status","type":"text","label":"狀態"}]}""");
                Add("README.txt", "Members: total, Orders: status. Everything passed.");
            }
            var candidate = new ReleaseCandidate("test-release", "system_scaffold",
                "表單 Orders：total(數字)；清單 Members：status(文字)", "site.zip", path);
            var pass = await gate.CheckAsync(candidate, default);
            Assert.True(pass.Allowed, pass.Code);
            var stop = await gate.CheckAsync(candidate with
            {
                Requirement = "表單 Orders：status(文字)；清單 Members：total(數字)"
            }, default);
            Assert.False(stop.Allowed);
            Assert.Equal("missing_requirement", stop.Code);
            Assert.Equal(pass.Sha256, stop.Sha256);
            var events = host.Services.GetRequiredService<IAuditService>().GetTraceEvents("test-release");
            Assert.Equal(2, events.Count);
            var codes = events.Select(e => JsonSerializer.Deserialize<JsonElement>(e.Details).GetProperty("code").GetString());
            Assert.Contains("matched", codes);
            Assert.Contains("missing_requirement", codes);
        }
        finally { temp.Delete(recursive: true); }
    }
}
