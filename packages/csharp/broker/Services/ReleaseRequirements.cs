using System.Globalization;
using System.Text.RegularExpressions;

namespace Broker.Services;

// Compile the confirmed input only. Never use a worker's description or its output as a requirement.
internal static class ReleaseRequirements
{
    private static readonly Regex Page = Rule(@"(表單|清單|列表|明細|form|list|detail)\s+([\p{L}\p{N}_-]+)\s*[:：]\s*(.+)");
    private static readonly Regex Field = Rule(@"([\p{L}\p{N}_-]+)\s*[(（]([\p{L}\p{N}_-]+)[)）]");
    private static readonly Regex Game = Rule(@"(?:請)?(?:生成|建立|製作)?(?:一個)?(?:網頁版)?(?:井字遊戲|井字棋|tic-tac-toe)(?:的?網頁)?(?:[，, ]+專案(?:名|名稱)(?:是|為|[:：])?\s*[\w-]+)?[。.]?");
    private static Regex Rule(string pattern) => new(@"\A" + pattern + @"\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static IReadOnlyList<SemanticNode> Compile(string kind, string requirement, int? requestedSeconds = null)
    {
        if (string.IsNullOrWhiteSpace(requirement) || requirement.Length > 8000)
            return [new("unresolved", "missing_contract")];
        var text = requirement.Trim();
        if (text.StartsWith("/建立 ", StringComparison.Ordinal)) text = text[4..].TrimStart();
        text = Regex.Replace(text, @"\s+#[\p{L}\p{N}_-]+\z", "", RegexOptions.NonBacktracking);
        if (kind == "system_scaffold" && text.StartsWith("完整系統雛形 ", StringComparison.Ordinal))
            text = text["完整系統雛形 ".Length..].TrimStart();
        switch (kind)
        {
            case "deployment" when text is ".NET publish ZIP for IIS (site_root)." or ".NET publish ZIP for IIS (iis_application).":
                return [new("deployment", "iis", [new("web_config", "true"), new("runtime_config", "true")])];
            case "code_gen" when Game.IsMatch(text):
                return [new("game", "tic-tac-toe", [new("cells", "9"), new("component", "BasicButton"),
                    new("action", "play"), new("action", "win"), new("action", "draw"), new("action", "reset")])];
            case "system_scaffold" or "code_gen":
                return ParsePages(text);
            case "doc_gen" when text.StartsWith("逐字：", StringComparison.Ordinal):
                return text[3..].Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(line => new SemanticNode("line", line)).ToArray();
            case "video" when requestedSeconds is >= 1 and <= 10:
                return [new("format", "mp4"), new("duration_ms", (requestedSeconds.Value * 1000).ToString(CultureInfo.InvariantCulture))];
            case "image" when requestedSeconds == null:
                return [new("format", "jpg")];
            case "photo_vr" or "landmark_vr":
                return [new("scene", "lumiere"), new("unresolved", "scene_fidelity")];
            default:
                return [new("unresolved", "unsupported_contract")];
        }
    }

    private static IReadOnlyList<SemanticNode> ParsePages(string text)
    {
        var pages = new List<SemanticNode>();
        foreach (var line in text.Split([';', '；', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var page = Page.Match(line);
            if (!page.Success) return [new("unresolved", "page_syntax")];
            var type = page.Groups[1].Value switch
            {
                "表單" => "form", "清單" or "列表" => "list", "明細" => "detail", var literal => literal
            };
            List<SemanticNode> children = [new("type", type)];
            foreach (var item in page.Groups[3].Value.Split(['、', ',', '，'], StringSplitOptions.TrimEntries))
            {
                var field = Field.Match(item);
                if (!field.Success) return [new("unresolved", "field_syntax")];
                var fieldType = field.Groups[2].Value switch
                {
                    "文字" or "文字輸入" => "text", "數字" or "數值" => "number",
                    "日期" => "date", "勾選" => "checkbox", "下拉" => "select",
                    "信箱" => "email", var literal => literal
                };
                if (fieldType is not ("text" or "email" or "password" or "number" or "textarea" or "date" or
                    "time" or "select" or "multiselect" or "checkbox" or "toggle" or "radio" or "color" or
                    "personinfo" or "phonelist" or "socialmedia" or "student" or "hidden"))
                    return [new("unresolved", "unsupported_field_type")];
                children.Add(new("field", field.Groups[1].Value, [new("type", fieldType)]));
            }
            pages.Add(new("page", page.Groups[2].Value, children));
        }
        return pages.Count > 0 ? pages : [new("unresolved", "empty_pages")];
    }
}
