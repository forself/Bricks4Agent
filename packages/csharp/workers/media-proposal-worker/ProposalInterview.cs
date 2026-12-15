using System.Globalization;
using System.Text.RegularExpressions;
using BrokerCore.Contracts;

namespace MediaProposalWorker;

internal static class ProposalInterview
{
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking;
    private static readonly Regex Label = new(
        @"(?:^|[\s，,、；;。|])(?<key>主體|主角|subject|場景|背景|scene|動作|action)\s*[:：=]", Options);

    // Only reject answers composed entirely of fillers, moods or placeholders.
    // Preserve an actual subject with modifiers, e.g. 「很美的紅色帆船」.
    private static readonly Regex Filler = new(
        @"隨便|隨意|任意|都可以|都可|都好|都行|皆可|不限|不知道|不確定|沒想法|你決定|你選|自由發揮|看你|無所謂|" +
        @"美麗|美好|美|漂亮|好看|療癒|治癒|可愛|浪漫|夢幻|舒服|放鬆|有質感|酷炫|感覺|感|氛圍|風格|" +
        @"請|幫我|給我|我想要|想要|我要|做|生成|一個|一張|一段|一點|一些|就好|就行|就可以|非常|超級|超|很|更|比較|的|吧|啦|什麼|" +
        @"主體|主角|場景|背景|動作|畫面|圖片|影片|短片|照片|東西|沒有|無|\b(anything|whatever|beautiful|pretty|nice|random|n/a|none)\b",
        Options);

    internal static bool IsSingleLineField(string value) =>
        value.Length <= 100 && !value.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) is
            UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator);

    private static bool Concrete(string? value) =>
        value != null && ReplySlot.Valid(value, true) && value is not ("未辨識" or "不適用") &&
        Filler.Replace(value, "").Any(char.IsLetterOrDigit);

    internal static object Ask(string brief, bool video, string? subject, string? scene, string? action)
    {
        var inferred = Extract(brief.Trim());
        subject ??= inferred.Subject;
        scene ??= inferred.Scene;
        action ??= inferred.Action;

        object Question(string field) => new { state = "clarify", field, question = MediaObservation.Question(field, brief) };
        if (!Concrete(subject)) return Question("subject");
        if (!Concrete(scene)) return Question("scene");
        if (!video) return new { state = "ready", subject, scene };
        if (!Concrete(action)) return Question("action");
        return new { state = "ready", subject, scene, action };
    }

    private static (string? Subject, string? Scene, string? Action) Extract(string brief)
    {
        var labels = Label.Matches(brief);
        if (labels.Count == 0)
        {
            // Keep empty slots: a missing scene must not shift the action into its place.
            var parts = brief.ReplaceLineEndings("\n").Split(['，', ',', '；', ';', '|', '\n'], StringSplitOptions.TrimEntries);
            return parts.Length is 2 or 3 ? (parts[0], parts[1], parts.ElementAtOrDefault(2)) : default;
        }

        var fields = new string?[3];
        for (var i = 0; i < labels.Count; i++)
        {
            var match = labels[i];
            var slot = match.Groups["key"].Value.ToLowerInvariant() switch
            {
                "主體" or "主角" or "subject" => 0,
                "場景" or "背景" or "scene" => 1,
                _ => 2
            };
            var end = i + 1 < labels.Count ? labels[i + 1].Index : brief.Length;
            var value = brief[(match.Index + match.Length)..end].Trim().TrimEnd('，', ',', '；', ';', '、', '。', '|').TrimEnd();
            // Conflicting labels require an explicit answer instead of picking a winner.
            fields[slot] = fields[slot] == null || fields[slot] == value ? value : "";
        }
        return (fields[0], fields[1], fields[2]);
    }
}
