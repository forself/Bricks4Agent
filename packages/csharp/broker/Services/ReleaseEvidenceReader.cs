using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HtmlAgilityPack;

namespace Broker.Services;

public sealed record ReleaseEvidence(string Sha256, IReadOnlyList<SemanticNode> Nodes);

public static class ReleaseEvidenceReader
{
    private const int MiB = 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly Regex Sensitive = new(
        @"@|[/\\=?]|[0-9][0-9 .()-]{4,}[0-9]|[a-z0-9_-]{24}|password|passwd|secret|token|api.?key|bearer|private.?key|connectionstring|cookie|密碼|金鑰|電話|姓名|地址|身分證|住址|手機|信箱|聯絡人|身分証|身份證|個資|憑證|路.{0,10}號",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static string Label(string? s) => s?.Trim() is { Length: > 0 and <= 64 } value &&
        !Sensitive.IsMatch(value) && value.All(c => char.IsLetterOrDigit(c) || " _-，。：、（）.(),:".Contains(c)) ? value : throw new InvalidDataException("Invalid or sensitive label.");

    public static async Task<ReleaseEvidence> ReadAsync(ReleaseCandidate candidate, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var nodes = new List<SemanticNode>();
            string hash;
            var ext = Path.GetExtension(candidate.FileName).ToLowerInvariant();
            if (candidate.FilePath is { } path)
            {
                if (candidate.Text != null || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
                await using var input = File.OpenRead(path);
                if (input.Length is <= 0 or > 100 * MiB || ext == ".zip" && input.Length > 32 * MiB) throw new InvalidDataException();
                hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(input, ct));
                input.Position = 0;
                if (ext == ".zip") await ReadPackage(input, nodes, candidate.Kind == "deployment", ct);
                else if (ext is ".mp4" or ".jpg" or ".jpeg" or ".png") ReadMedia(input, ext, candidate.Measurements, nodes);
                else if (ext is ".html" or ".htm" or ".txt" or ".md")
                    ReadContent(await Decode(input, input.Length, ct), ext, nodes);
            }
            else if (candidate.Text is { Length: > 0 and <= MiB } text && ext is not (".zip" or ".mp4" or ".png" or ".jpg" or ".jpeg"))
            {
                hash = Convert.ToHexStringLower(SHA256.HashData(Utf8.GetBytes(text)));
                ReadContent(text, ext, nodes);
            }
            else throw new InvalidDataException();
            ct.ThrowIfCancellationRequested();
            if (candidate.ExpectedSha256 != null && !hash.Equals(candidate.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Release SHA-256 mismatch.");
            if (nodes.Count is 0 or > 4096) throw new InvalidDataException("No usable evidence.");
            return new(hash, nodes.ToArray());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or JsonException or OverflowException or FormatException
                                   or InvalidOperationException or NotSupportedException or KeyNotFoundException)
        {
            throw new InvalidDataException("Unreadable release content.");
        }
    }

    private static async Task<string> Decode(Stream input, long length, CancellationToken ct)
    {
        if (length is <= 0 or > 16 * MiB) throw new InvalidDataException();
        var bytes = new byte[(int)length];
        await input.ReadExactlyAsync(bytes, ct);
        if (input.ReadByte() != -1) throw new InvalidDataException();
        return Utf8.GetString(bytes).TrimStart('\uFEFF');
    }

    private static async Task ReadPackage(Stream input, List<SemanticNode> nodes, bool deployment, CancellationToken ct)
    {
        using var zip = new ZipArchive(input, ZipArchiveMode.Read);
        if (zip.Entries.Count > 2048) throw new InvalidDataException();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int assemblies = 0;
        bool game = false, gameShell = false, siteShell = false, boot = false;
        var pages = new HashSet<string>(StringComparer.Ordinal);
        string[]? listed = null;
        var runtime = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long budget = 64 * MiB, evidenceBudget = 20 * MiB;
        int nodeBudget = 16384;
        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var name = entry.FullName;
            if (name.Length > 256 || name.Contains('\\') || name.Contains(':') || name.StartsWith('/') ||
                name.Split('/').Contains("..") || !seen.Add(name) || entry.Length < 0 || entry.Length > budget ||
                entry.Length > 200 * entry.CompressedLength) throw new InvalidDataException();
            budget -= entry.Length;
            if (deployment && !name.Contains('/') && name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && entry.Length >= 64)
            {
                using var binary = entry.Open();
                if (binary.ReadByte() == 'M' && binary.ReadByte() == 'Z') assemblies++;
            }
            if (deployment) continue;
            if (name.StartsWith("site/", StringComparison.Ordinal)) name = name[5..];
            if (!runtime.Add(name)) throw new InvalidDataException();
            var definition = Regex.IsMatch(name, @"\Adefinitions/[a-z0-9-]+\.json\z");
            if (name.StartsWith("definitions/", StringComparison.OrdinalIgnoreCase) && !definition && !name.EndsWith('/'))
                throw new InvalidDataException();
            if (!definition && name is not ("game.js" or "index.html" or "site.json" or "boot.js"))
            {
                if (name.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith(".htm", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
                continue;
            }
            if (entry.Length > evidenceBudget || name != "index.html" && entry.Length > MiB) throw new InvalidDataException();
            evidenceBudget -= entry.Length;
            using var stream = entry.Open();
            var content = await Decode(stream, entry.Length, ct);
            if (name == "site.json")
            {
                using var index = JsonDocument.Parse(content, new JsonDocumentOptions { AllowDuplicateProperties = false });
                if (index.RootElement.GetProperty("format").GetString() != "definition-site-v1") throw new InvalidDataException();
                listed = index.RootElement.GetProperty("pages").Deserialize<string[]>() ?? throw new InvalidDataException();
            }
            else if (definition)
            {
                pages.Add(Path.GetFileNameWithoutExtension(name));
                ReadDefinition(content, nodes);
                nodeBudget -= 1 + nodes[^1].Children!.Sum(child => 1 + (child.Children?.Count ?? 0));
                if (nodeBudget < 0) throw new InvalidDataException();
            }
            else
            {
                // Pin the reviewed game template, never match keywords inside comments or descriptions.
                var digest = Convert.ToHexStringLower(SHA256.HashData(Utf8.GetBytes(content.Replace("\r\n", "\n"))));
                if (name == "boot.js")
                {
                    if (digest != "d2b1a2e31eca4fbb528de400fc27bf5fbe591c838c1950ab5f0beb80c31e1d02") throw new InvalidDataException();
                    boot = true;
                }
                else if (name == "game.js")
                {
                    if (digest != "9a777a96feac7f3aca7b6f0a87066586036a6acc874b6bfb20916245e47409b0") throw new InvalidDataException();
                    game = true;
                }
                else if (digest == "b36a589bcfc917fcd87dea0b7cb672881d034a0aaca791f048de5bbfadc5a389") gameShell = true;
                else if (digest == "802af55fce0d3f03031c4c498eafc30dab3610bd191fb7d6c42d8883eb77ac20") siteShell = true;
                else ReadContent(content, ".html", nodes);
            }
        }
        if (game != gameShell) throw new InvalidDataException();
        if (siteShell || pages.Count > 0 || boot)
        {
            if (game || !siteShell || !boot || listed == null || listed.Length != pages.Count || !pages.SetEquals(listed)
                || pages.Count == 0) throw new InvalidDataException("Incomplete definition site.");
        }
        if (game)
        {
            if (!runtime.Contains("runtime/ui_components/index.js") || !runtime.Contains("site.json")) throw new InvalidDataException();
            nodes.Add(new("game", "tic-tac-toe", [new("cells", "9"), new("component", "BasicButton"),
                new("action", "play"), new("action", "win"), new("action", "draw"), new("action", "reset")]));
        }
        if (deployment)
        {
            if (assemblies == 0 || !seen.Contains("web.config") || !seen.Any(n => !n.Contains('/') &&
                n.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException();
            nodes.Add(new("deployment", "iis", [Number("assemblies", assemblies), new("web_config", "true"), new("runtime_config", "true")]));
        }
    }

    private static SemanticNode Number(string kind, int count) => new(kind, count.ToString(CultureInfo.InvariantCulture));

    private static void ReadDefinition(string content, List<SemanticNode> nodes)
    {
        using var doc = JsonDocument.Parse(content, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var page = doc.RootElement;
        static string Get(JsonElement item, string key) => Label(item.GetProperty(key).GetString());
        var fields = page.GetProperty("fields");
        var type = Get(page, "type");
        if (type is not ("form" or "detail" or "list") || fields.GetArrayLength() is 0 or > 1024) throw new InvalidDataException();
        List<SemanticNode> children = [new("type", type)];
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in fields.EnumerateArray())
        {
            var name = Get(field, "name");
            if (!names.Add(name)) throw new InvalidDataException();
            List<SemanticNode> properties = [new("type", Get(field, "type"))];
            properties.Add(new("label", Get(field, "label")));
            children.Add(new("field", name, properties));
        }
        nodes.Add(new("page", Get(page, "name"), children));
    }

    private static void ReadContent(string text, string ext, List<SemanticNode> nodes)
    {
        if (ext is not (".html" or ".htm"))
        {
            if (text.Length > MiB || text.Contains('\0')) throw new InvalidDataException();
            using var reader = new StringReader(text);
            while (reader.ReadLine() is { } line)
            {
                var value = line.Trim();
                if (value.Length == 0) continue;
                if (nodes.Count >= 4096 || value.Length > 2048 || Sensitive.IsMatch(value) || value.Any(char.IsControl)
                    || value.Contains('<') || value.Contains('>')) throw new InvalidDataException();
                nodes.Add(new("line", value));
            }
            return;
        }
        if (text.Length > MiB && !text.Contains("lumiere-standalone-payload")) throw new InvalidDataException();
        var html = new HtmlDocument { OptionMaxNestedChildNodes = 128 };
        try { html.LoadHtml(text); }
        catch (Exception) { throw new InvalidDataException("Invalid HTML structure."); }
        var count = nodes.Count;
        foreach (var node in html.DocumentNode.Descendants())
        {
            if (node.Name == "script" && node.Id == "lumiere-standalone-payload" && node.GetAttributeValue("type", "") == "application/json")
            {
                if (node.Ancestors().Any(n => n.Name is "template" or "noscript") || nodes.Any(n => n.Kind == "scene"))
                    throw new InvalidDataException();
                ReadScene(node.InnerHtml, nodes);
                continue;
            }
            if (node.Name is not ("h1" or "h2" or "h3" or "button" or "input" or "label" or "select" or "form" or "nav" or "canvas" or "a" or "table" or "textarea" or "video" or "img")) continue;
            if (node.GetAttributeValue("type", "").Equals("hidden", StringComparison.OrdinalIgnoreCase) || node.AncestorsAndSelf().Any(n =>
                n.Name is "template" or "noscript" or "script" or "style" || n.Attributes.Contains("hidden"))) continue;
            List<SemanticNode> properties = [];
            if (node.Attributes["type"] is { } type) properties.Add(new("type", Label(type.Value)));
            if (node.Name is "h1" or "h2" or "h3" or "button" or "label" or "a")
            {
                var visibleText = node.Descendants().OfType<HtmlTextNode>().Where(t => !t.Ancestors().Any(a =>
                    a.Name is "script" or "style" or "template" or "noscript" || a.Attributes.Contains("hidden")));
                var label = HtmlEntity.DeEntitize(string.Concat(visibleText.Select(t => t.Text))).Trim();
                if (label.Length > 0) properties.Add(new("label", Label(label)));
            }
            if (nodes.Count >= 4096) throw new InvalidDataException();
            nodes.Add(new("element", node.Name, properties));
        }
        if (nodes.Count == count) throw new InvalidDataException();
    }

    private static void ReadScene(string payload, List<SemanticNode> nodes)
    {
        if (payload.Length > 8 * MiB) throw new InvalidDataException();
        using var doc = JsonDocument.Parse(payload, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var levels = doc.RootElement.GetProperty("project").GetProperty("building").GetProperty("levels");
        int Count(string key)
        {
            int count = 0;
            foreach (var level in levels.EnumerateArray())
                if (level.TryGetProperty(key, out var items))
                    foreach (var item in items.EnumerateArray())
                    {
                        if (string.IsNullOrWhiteSpace(item.GetProperty("id").GetString())) throw new InvalidDataException();
                        count++;
                    }
            return count;
        }
        var walls = Count("walls");
        var objects = Count("objects");
        if (walls + objects == 0) throw new InvalidDataException();
        nodes.Add(new("scene", "lumiere", [Number("levels", levels.GetArrayLength()), Number("walls", walls), Number("objects", objects)]));
    }

    private static void ReadMedia(Stream input, string ext, string? measurements, List<SemanticNode> nodes)
    {
        Span<byte> header = stackalloc byte[24];
        input.ReadExactly(header);
        int width, height;
        nodes.Add(new("format", ext == ".jpeg" ? "jpg" : ext[1..]));
        if (ext == ".mp4")
        {
            if (!header[4..8].SequenceEqual("ftyp"u8) || measurements is not { Length: > 0 and <= 512 })
                throw new InvalidDataException();
            decimal milliseconds;
            if (measurements.TrimStart().StartsWith('{'))
            {
                using var json = JsonDocument.Parse(measurements, new JsonDocumentOptions { AllowDuplicateProperties = false });
                var values = json.RootElement;
                width = values.GetProperty("width").GetInt32();
                height = values.GetProperty("height").GetInt32();
                var durations = values.EnumerateObject().Where(p => p.Name is "duration" or "seconds" or "duration_seconds" or "duration_ms").ToArray();
                if (durations.Length != 1) throw new InvalidDataException();
                milliseconds = durations[0].Value.GetDecimal() * (durations[0].Name == "duration_ms" ? 1 : 1000);
            }
            else
            {
                var m = Regex.Match(measurements, @"\A片長：([0-9]{1,5}(?:\.[0-9]{1,3})?) 秒\r?\n解析度：([1-9][0-9]{0,4}) [×x] ([1-9][0-9]{0,4})\z");
                if (!m.Success) throw new InvalidDataException();
                milliseconds = decimal.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 1000;
                width = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                height = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
            }
            if (milliseconds is <= 0 or > int.MaxValue || milliseconds != decimal.Truncate(milliseconds)) throw new InvalidDataException();
            nodes.Add(Number("duration_ms", (int)milliseconds));
        }
        else if (ext == ".png")
        {
            if (!header.StartsWith((ReadOnlySpan<byte>)[137, 80, 78, 71, 13, 10, 26, 10]) ||
                !header[12..16].SequenceEqual("IHDR"u8)) throw new InvalidDataException();
            width = BinaryPrimitives.ReadInt32BigEndian(header[16..]);
            height = BinaryPrimitives.ReadInt32BigEndian(header[20..]);
        }
        else
        {
            if (header[0] != 255 || header[1] != 216) throw new InvalidDataException();
            input.Position = 2;
            // Skip APP/EXIF segments without reading their contents. Only SOF carries dimensions.
            while (true)
            {
                if (input.Position > MiB || input.ReadByte() != 255) throw new InvalidDataException();
                var marker = input.ReadByte();
                input.ReadExactly(header[..2]);
                int length = BinaryPrimitives.ReadUInt16BigEndian(header);
                if (length < 2 || input.Position + length - 2 > input.Length || marker is 0xda or 0xd9) throw new InvalidDataException();
                if (marker is 0xc0 or 0xc1 or 0xc2)
                {
                    if (length < 8) throw new InvalidDataException();
                    input.ReadExactly(header[..5]);
                    height = BinaryPrimitives.ReadUInt16BigEndian(header[1..]);
                    width = BinaryPrimitives.ReadUInt16BigEndian(header[3..]);
                    break;
                }
                input.Position += length - 2;
            }
        }
        if (width is <= 0 or > 65535 || height is <= 0 or > 65535) throw new InvalidDataException();
        nodes.Add(new("resolution", FormattableString.Invariant($"{width}x{height}")));
    }
}
