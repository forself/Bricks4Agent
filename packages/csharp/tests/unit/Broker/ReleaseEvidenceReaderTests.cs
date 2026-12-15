using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Broker.Services;

namespace Unit.Tests.Broker;

public sealed class ReleaseEvidenceReaderTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("b4a-evidence-");
    public void Dispose() => _root.Delete(recursive: true);

    private static ReleaseCandidate Text(string text, string name = "out.txt") =>
        new("id", "document", "do not copy request", name, Text: text);

    private ReleaseCandidate Package(params (string Path, string Body)[] files)
    {
        var pages = files.Where(f => f.Path.StartsWith("site/definitions/", StringComparison.Ordinal))
            .Select(f => Path.GetFileNameWithoutExtension(f.Path)).ToArray();
        if (pages.Length > 0)
        {
            var repo = new DirectoryInfo(AppContext.BaseDirectory);
            while (!File.Exists(Path.Combine(repo.FullName, "templates", "definition-site", "boot.js")))
                repo = repo.Parent ?? throw new DirectoryNotFoundException("Missing templates/definition-site.");
            var shell = Path.Combine(repo.FullName, "templates", "definition-site");
            files = [.. files, ("site/index.html", File.ReadAllText(Path.Combine(shell, "index.html"))),
                ("site/boot.js", File.ReadAllText(Path.Combine(shell, "boot.js"))),
                ("site/site.json", System.Text.Json.JsonSerializer.Serialize(new { format = "definition-site-v1", pages }))];
        }
        var path = Path.Combine(_root.FullName, $"{Guid.NewGuid():N}.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            foreach (var file in files)
            {
                using var stream = zip.CreateEntry(file.Path).Open();
                stream.Write(Encoding.UTF8.GetBytes(file.Body));
            }
        return new("id", "system_scaffold", "do not copy request", "site.zip", FilePath: path,
            ExpectedSha256: Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
    }

    private static Task<ReleaseEvidence> Read(ReleaseCandidate candidate) =>
        ReleaseEvidenceReader.ReadAsync(candidate, CancellationToken.None);

    [Fact]
    public async Task OnlyActualDefinitionsAreEvidence()
    {
        var package = Package(("site/README.txt", "fake"), ("site/definition-template.json", "fake"),
            ("appsettings.json", "fake"), ("report/manifest.json", "fake"),
            ("site/definitions/books.json", """
                {"type":"form","name":"Books","fields":[{"name":"title","type":"text","label":"書名","default":"fake"}]}
                """));
        var evidence = await Read(package);
        Assert.Equal(package.ExpectedSha256, evidence.Sha256, ignoreCase: true);
        var page = Assert.Single(evidence.Nodes);
        Assert.Equal(("page", "Books"), (page.Kind, page.Value));
        Assert.Equal(new SemanticNode("type", "form"), page.Children![0]);
        var field = page.Children[1];
        Assert.Equal(("field", "title"), (field.Kind, field.Value));
        Assert.Equal(new SemanticNode("type", "text"), field.Children![0]);
        Assert.Equal(new SemanticNode("label", "書名"), field.Children[1]);
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(package with { ExpectedSha256 = new string('0', 64) }));
    }

    [Fact]
    public async Task NoSelfReportedSuccessOrZipBombs()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(Package(
            ("site/site.json", """{"pages":["tic-tac-toe"]}"""), ("report/browser-qa.json", """{"passed":true}"""),
            ("site/README.txt", "game won"), ("site/index.html", "<title>game</title>"))));
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(Package(
            ("index.html", "<button>Save</button>"), ("asset", new string('x', 512 * 1024)))));
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(Package(
            ("index.html", "<button>Save</button>"), ("../index.html", "discard"))));
    }

    [Fact]
    public async Task DeploymentOnlyReportsStructuralMarkers()
    {
        var zip = Package(("web.config", "fake-secret"), ("fake.dll", "MZ" + new string(' ', 80)),
            ("fake.runtimeconfig.json", "fake-secret"));
        var root = Assert.Single((await Read(zip with { Kind = "deployment" })).Nodes);
        Assert.Equal(("deployment", "iis"), (root.Kind, root.Value));
        Assert.Equal(new SemanticNode("assemblies", "1"), root.Children![0]);
        Assert.Equal(new SemanticNode("web_config", "true"), root.Children[1]);
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(zip));
    }

    [Fact]
    public async Task GameKeywordsInCommentsOrReportsCannotClaimGameplay()
    {
        var package = Package(("site/game.js", "// function play(index) { board[index] = player; }"),
            ("report/browser-qa.json", "reset works"), ("site/index.html", "<h1>Play</h1>"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(package));
    }

    [Fact]
    public async Task HtmlOnlyDescribesStructureNeverActions()
    {
        var evidence = await Read(Text("""
            <script>const x = '<button>fake</button>'</script>
            <input type="text" value="fake"><button onclick="fake()">送出</button>
            <button hidden>fake</button><p>All tests passed.</p>
            """, "page.html"));
        Assert.Equal(2, evidence.Nodes.Count);
        var button = evidence.Nodes[1];
        Assert.Equal(("element", "button"), (button.Kind, button.Value));
        Assert.Equal(new SemanticNode("label", "送出"), Assert.Single(button.Children!));
        Assert.Equal(new SemanticNode("type", "text"), Assert.Single(evidence.Nodes[0].Children!));
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(Text("<p>reset works</p>", "index.html")));
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(Text("<h1>fake@example.org</h1>", "index.html")));
    }

    [Fact]
    public async Task NoSilentFieldLineOrElementTruncation()
    {
        var fields = Enumerable.Range(1, 70).Select(i => new { name = $"f{i}", type = "text", label = $"欄位{i}" });
        var page = System.Text.Json.JsonSerializer.Serialize(new { name = "Orders", type = "list", fields });
        var node = Assert.Single((await Read(Package(("site/definitions/orders.json", page)))).Nodes);
        Assert.Equal(71, node.Children!.Count);
        Assert.Equal("f70", node.Children[^1].Value);
        Assert.Equal(90, (await Read(Text(string.Join("\n", Enumerable.Repeat("內容", 90))))).Nodes.Count);
        Assert.Equal(90, (await Read(Text(string.Concat(Enumerable.Repeat("<input>", 90)), "a.html"))).Nodes.Count);
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(Text(string.Concat(Enumerable.Repeat("x\n", 4097)))));
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(Text("ok\n" + new string('x', 2049))));
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(Package(("site/definitions/orders.json",
            page.Replace("\"type\":\"text\"", "\"missing\":\"text\"")))));
    }

    [Fact]
    public async Task StandaloneSceneCountsGeometryNotDescription()
    {
        var evidence = await Read(Package(("site/index.html", """
            <script id="lumiere-standalone-payload" type="application/json">
            {"place":{"label":"fake"},"project":{"building":{"levels":[{"objects":[{"id":"a"},{"id":"b"}],"walls":[{"id":"w"}]}]}}}
            </script>
            """)));
        var scene = Assert.Single(evidence.Nodes);
        Assert.Equal(("scene", "lumiere"), (scene.Kind, scene.Value));
        Assert.Equal(new SemanticNode("objects", "2"), scene.Children![2]);
    }

    [Fact]
    public async Task TextIsContentNotAPathAndHashCoversOriginalBytes()
    {
        var text = "玉山海拔 3952 公尺";
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(Text(text + "\nAPI_KEY: fake")));
        var result = await Read(Text(text));
        Assert.Equal(new SemanticNode("line", text), Assert.Single(result.Nodes));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text))), result.Sha256);
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(Text(" ")));
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(Text(new string('x', 1024 * 1024 + 1))));
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(Text("test") with { ExpectedSha256 = "bad" }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ReleaseEvidenceReader.ReadAsync(Text("test"), new CancellationToken(true)));
    }

    [Fact]
    public async Task PngResolutionComesFromPhysicalHeader()
    {
        var path = Path.Combine(_root.FullName, "photo.png");
        await File.WriteAllBytesAsync(path, Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII="));
        var image = await Read(new ReleaseCandidate("id", "image", "photo", "photo.png", FilePath: path));
        Assert.Equal(new SemanticNode("format", "png"), image.Nodes[0]);
        Assert.Equal(new SemanticNode("resolution", "1x1"), image.Nodes[1]);
    }

    [Fact]
    public async Task MediaOnlyRetainsNumericMeasurementsFromRecognizedFile()
    {
        var path = Path.Combine(_root.FullName, "clip.mp4");
        await File.WriteAllBytesAsync(path, "0000ftypisom000000000000"u8.ToArray());
        var candidate = new ReleaseCandidate("id", "video", "clip", "clip.mp4", FilePath: path,
            Measurements: "片長：3.01 秒\n解析度：384 × 256");
        var evidence = await Read(candidate);
        Assert.Equal(new SemanticNode("format", "mp4"), evidence.Nodes[0]);
        Assert.Equal(new SemanticNode("duration_ms", "3010"), evidence.Nodes[1]);
        Assert.Equal(new SemanticNode("resolution", "384x256"), evidence.Nodes[2]);
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(candidate with { Measurements = null }));
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(candidate with { Measurements = "3.01 秒" }));
        var json = """{"duration_ms":3010,"width":384,"height":256}""";
        Assert.Equal(evidence.Nodes.ToArray(), (await Read(candidate with { Measurements = json })).Nodes.ToArray());
        await File.WriteAllTextAsync(path, "not a video file");
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(candidate));
    }
}
