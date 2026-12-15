using System.Globalization;
using System.Text;

namespace BrokerCore.Contracts;

// A model can supply a slot, never the labels, order, separators or number of slots.
public static class ReplySlot
{
    public static bool Valid(string? value, bool allowNumericSeparators = false)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 100 || value.Trim() != value ||
            !value.Any(char.IsLetterOrDigit)) return false;
        var text = value.Normalize(NormalizationForm.FormKC);
        if (text.Length > 100 || text.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) return false;
        for (int i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsLetterOrDigit(c) || c is ' ' or '-' or '+' or '%' or '°' or '×' or '/' or '(' or ')' ||
                char.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            if (allowNumericSeparators && c is '.' or ':' && i > 0 && i + 1 < text.Length &&
                char.IsAsciiDigit(text[i - 1]) && char.IsAsciiDigit(text[i + 1])) continue;
            return false;
        }
        return true;
    }
}

public sealed record MediaObservation(string Subject, string Scene, string Action)
{
    public static string Question(string field, string brief)
    {
        var calm = brief.Contains("療癒", StringComparison.Ordinal) || brief.Contains("放鬆", StringComparison.Ordinal);
        var (label, example) = field switch
        {
            "subject" => ("主體", calm ? "白色紙船" : "紅色帆船"),
            "scene" => ("場景", calm ? "清晨的荷花池" : "平靜湖面"),
            "action" => ("動作", calm ? "緩緩向右漂移" : "向右航行"),
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };
        return $"要呈現的{label}是什麼？例如「{example}」。請回覆一個可見的{label}。";
    }

    public string Description => $"主體：{Subject}\n場景：{Scene}\n動作：{Action}";
    public static bool ValidPhrase(string? value) => ReplySlot.Valid(value);
    public bool ValidFor(string kind) => ValidPhrase(Subject) && ValidPhrase(Scene) && ValidPhrase(Action) &&
        Subject != "不適用" && Scene != "不適用" &&
        (kind == "image" && Action == "不適用" || kind == "video" && Action != "不適用");

    public static MediaObservation? Parse(string description, string kind)
    {
        if (description.Length > 311) return null;
        var lines = description.Split('\n');
        if (lines.Length != 3 || lines.Any(s => s.Length <= 3)) return null;
        var result = new MediaObservation(lines[0][3..], lines[1][3..], lines[2][3..]);
        return result.Description == description && result.ValidFor(kind) ? result : null;
    }
}
