using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Bricks4Agent.Requests;

namespace Broker.Services;

// These are intents, not capability names. No parser output can supply a principal,
// endpoint, script, grant, confirmation token, or reference to a previous result.
internal sealed record RequestStep(string Path, string Kind, string Value,
    ImmutableArray<RequestStep> Children, int Seconds = 0, string? Revision = null)
{
    public bool NeedsReview => Kind is "image" or "video" or "landmark" or "subject" or "scene" or "action"
        or "site_rebuild" or "system_scaffold" or "code_modify" or "doc_gen" or "code_gen" or "task_management";

    public IEnumerable<RequestStep> Leaves()
    {
        if (Kind != "sequence") yield return this;
        else
            foreach (var child in Children)
                foreach (var leaf in child.Leaves()) yield return leaf;
    }

    public void Describe(StringBuilder output)
    {
        var label = Kind switch
        {
            "sequence" => "依序處理",
            "question" => "一般問答",
            "query" => "資料問答",
            "search" => "網頁搜尋",
            "rail" => "臺鐵查詢",
            "hsr" => "高鐵查詢",
            "bus" => "公車查詢",
            "flight" => "航班查詢",
            "image" => "圖片提案",
            "video" => $"短片提案（{Seconds} 秒）",
            "landmark" => "地標 VR 提案",
            "subject" => "修改媒體主體",
            "scene" => "修改媒體場景",
            "action" => "修改媒體動作",
            "site_rebuild" => "網站重製草稿",
            "system_scaffold" => "系統雛形草稿",
            "code_modify" => "修改程式草稿",
            "doc_gen" => "文件草稿",
            "code_gen" => "製作程式草稿",
            "task_management" => "任務草稿",
            _ => throw new FormatException()
        };
        output.Append(Path).Append(' ').Append(label).Append('：')
            .Append(Kind == "sequence" ? $"{Children.Length} 項" : Value).Append('\n');
        foreach (var child in Children) child.Describe(output);
        if (Kind is "site_rebuild" or "system_scaffold" or "code_modify" or "doc_gen" or "code_gen" or "task_management")
        {
            // Use the same phase order as the later draft, not another inferred plan.
            var position = 0;
            foreach (var phase in HighLevelCoordinator.BuildProposedPhases(Kind))
            {
                var title = phase.PhaseId switch
                {
                    "clarify" => "釐清範圍", "collect" => "蒐集資料", "draft" => "撰寫文件", "review" => "審查與交付",
                    "requirements" => "分析需求", "design" => "規劃設計", "implement" => "產生雛形",
                    "test" or "verify" => "驗證成果", "package" => "封裝", "deliver" => "交付成果",
                    "crawl" => "擷取來源網站", "extract" => "拆解版面", "generate" => "產生元件定義",
                    "inspect" => "檢查相關資料", "build" => "製作成果", "handoff" => "移交",
                    _ => throw new FormatException()
                };
                output.Append(Path).Append('.').Append(++position).Append(" 預定階段：").Append(title).Append('\n');
            }
        }
    }
}

internal sealed record RequestWorkPackage(ImmutableArray<RequestStep> Children, string Preview)
{
    public IEnumerable<RequestStep> Leaves => Children.SelectMany(step => step.Leaves());

    public static RequestWorkPackage Parse(string text, Func<string, string> draftType) =>
        Validate(IsolatedRequestParser.Parse(text), draftType);

    // A menu selection or a typed prefix has already chosen the template. A slot
    // cannot select another template, even when it contains a command separator.
    public static RequestWorkPackage Slot(string kind, string text, int seconds = 0, string? revision = null)
    {
        var value = IsolatedRequestParser.ParseSlot(text);
        if (value != text) throw new FormatException();
        return Build([Leaf("1", kind, value, seconds, revision)]);
    }

    internal static RequestWorkPackage Validate(IReadOnlyList<RequestPart> parts, Func<string, string> draftType)
    {
        if (parts.Count is < 1 or > 64) throw new FormatException();
        var cursor = 0;
        ImmutableArray<RequestStep> ReadGroup(int depth, string prefix)
        {
            if (depth > 5) throw new FormatException();
            var children = ImmutableArray.CreateBuilder<RequestStep>();
            while (cursor < parts.Count && parts[cursor].Depth >= depth)
            {
                var part = parts[cursor++];
                if (part.Depth != depth) throw new FormatException();
                var path = prefix + (children.Count + 1).ToString(CultureInfo.InvariantCulture);
                if (part.Kind == "sequence")
                {
                    if (part.Value != "") throw new FormatException();
                    children.Add(new(path, "sequence", "", ReadGroup(depth + 1, path + ".")));
                    continue;
                }
                if (part.Kind is not ("question" or "search" or "rail" or "hsr" or "bus" or "flight"
                    or "create" or "image" or "video")) throw new FormatException();
                var kind = part.Kind == "create" ? draftType(part.Value) : part.Kind;
                var value = part.Value;
                var seconds = 0;
                if (kind == "video")
                {
                    var duration = Regex.Match(value, @"^([0-9]+)\s*秒\s*[:：,，]?\s*", RegexOptions.NonBacktracking);
                    seconds = 3;
                    if (duration.Success)
                    {
                        if (!int.TryParse(duration.Groups[1].Value, out seconds)) throw new FormatException();
                        value = value[duration.Length..];
                    }
                }
                children.Add(Leaf(path, kind, value, seconds));
            }
            if (children.Count == 0) throw new FormatException();
            return children.ToImmutable();
        }
        var roots = ReadGroup(0, "");
        if (cursor != parts.Count) throw new FormatException();
        return Build(roots);
    }

    private static RequestStep Leaf(string path, string kind, string value, int seconds, string? revision = null)
    {
        if (kind == "sequence" || string.IsNullOrWhiteSpace(value) || value != value.Trim() || value.Length > 2400 ||
            value.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) is UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) ||
            kind is "image" or "video" && value.Length > 2000 ||
            kind == "landmark" && value.Length > 160 ||
            (kind == "video" ? seconds is < 1 or > 10 : seconds != 0) ||
            (kind is "subject" or "scene" or "action" ? revision == null || !MediaProposal.ValidText(value) : revision != null))
            throw new FormatException();
        return new(path, kind, value, [], seconds, revision);
    }

    private static RequestWorkPackage Build(ImmutableArray<RequestStep> roots)
    {
        var leaves = roots.SelectMany(r => r.Leaves()).ToArray();
        // The existing channels have one mutable draft/approval per owner. Never
        // silently overwrite one or proceed past an unresolved human decision.
        if (leaves.Take(leaves.Length - 1).Any(s => s.NeedsReview))
            throw new ReviewBoundaryException();
        var text = new StringBuilder($"待確認工作包｜共 {leaves.Length} 步\n");
        foreach (var child in roots) child.Describe(text);
        text.Append("執行：依序處理，失敗即停止。")
            .Append(leaves[^1].NeedsReview ? "生成前另需確認草稿或提案。" : "各步獨立，不轉傳答案。")
            .Append("\n狀態：尚未派工，10 分鐘內有效。");
        if (text.Length > 4600) throw new FormatException();
        return new(roots, text.ToString());
    }

    internal sealed class ReviewBoundaryException : FormatException;
}

internal readonly record struct PackageOwner(bool Portal, string Sender, string User);

internal sealed class PendingWorkPackages(TimeProvider clock)
{
    private sealed record Entry(string User, string Token, DateTimeOffset Deadline, RequestWorkPackage Package);
    private readonly Dictionary<(bool Portal, string Sender), Entry> _entries = new();
    private readonly Lock _gate = new();

    public string? Offer(PackageOwner owner, RequestWorkPackage package)
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            foreach (var expired in _entries.Where(e => e.Value.Deadline <= now).Select(e => e.Key).ToList())
                _entries.Remove(expired);
            var key = (owner.Portal, owner.Sender);
            if (_entries.Count >= 1024 && !_entries.ContainsKey(key)) return null;
            var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            _entries[key] = new(owner.User, token, now.AddMinutes(10), package);
            return token;
        }
    }

    public void InvalidateSender(bool portal, string sender)
    {
        lock (_gate) _entries.Remove((portal, sender));
    }

    public RequestWorkPackage? Take(PackageOwner owner, string token)
    {
        lock (_gate)
        {
            var key = (owner.Portal, owner.Sender);
            if (!_entries.TryGetValue(key, out var pending) || pending.User != owner.User || pending.Token != token) return null;
            _entries.Remove(key);
            return pending.Deadline > clock.GetUtcNow() ? pending.Package : null;
        }
    }
}
