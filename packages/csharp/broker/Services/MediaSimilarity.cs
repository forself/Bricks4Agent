using System.Text;
using System.Text.RegularExpressions;
using BrokerCore.Contracts;

namespace Broker.Services;

// Asymmetric coverage: a detailed caption may contain background details the user
// did not ask for. Repeated words do not earn credit, and fields cannot compensate
// for one another. These are versioned text rules, not a probability of correctness.
internal static class MediaSimilarity
{
    internal const string Version = "media-slots-v1";
    internal sealed record Field(string Name, int Matched, int Required, bool Conflict)
    {
        public int Percent => Required == 0 ? 0 : Matched * 100 / Required;
    }

    private static readonly Dictionary<string, string> Vocabulary = BuildVocabulary();
    private static readonly Regex Tokens = new(
        string.Join("|", Vocabulary.Keys.Where(k => k[0] > 127).OrderByDescending(k => k.Length)
            .Select(Regex.Escape)) + @"|[a-z0-9]+|[\p{L}\p{N}]|[.,;!?:、。\n]",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static Dictionary<string, string> BuildVocabulary()
    {
        string[] rows =
        [
            "紅色 紅色 紅 red", "藍色 藍色 藍 蓝色 蓝 blue", "白色 白色 白 white",
            "黑色 黑色 黑 black", "黃色 黃色 黃 yellow", "綠色 綠色 綠 green",
            "帆船 帆船 sailboat sailboats", "汽車 汽車 轎車 car cars", "自行車 單車 自行車 腳踏車 bicycle bike",
            "湖面 湖面 湖泊 湖水 湖上 湖 lake", "海面 海面 大海 海洋 海上 sea ocean",
            "平靜 平靜 寧靜 平穩 calm quiet", "清晨 清晨 早晨 晨間 morning",
            "街道 街道 街頭 街景 street", "日落 日落 夕陽 落日 sunset", "日出 日出 sunrise",
            "航行 航行 行駛 駛過 航過 航向 sailing sails", "移動 移動 移行 moving moves",
            "向右 往右 向右 朝右 由左至右 從左到右 rightward", "向左 往左 向左 朝左 由右至左 從右到左 leftward",
            "緩慢 緩慢 慢慢 slowly", "快速 快速 迅速 quickly", "奔跑 奔跑 跑步 running runs",
            "台北 臺北 台北 taipei", "天空 天空 sky", "陽光 日光 陽光 sunlight", "飛行 飛行 飛翔 flying",
            "NEG 沒有 未見 未出現 不見 看不到 看不見 不含 不要 並非 不是 無 未 不 no not without",
            "SKIP 很美 美麗 美好 漂亮 好看 療癒 治癒 可愛 浪漫 夢幻 舒服 放鬆 有質感 酷炫 好看的 很有感覺 超級 非常 beautiful pretty nice",
            "SKIP 畫面中 畫面 影片中 圖片中 一艘 一個 一輛 一台 一張 一片 一隻 一座 一條 一位 一名 一間 一棟 正在 可以看到 可見 有 的 地 於 在 了 與 和 及 並 上 中 是 a an the of and in on is are with"
        ];
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var words = row.Split(' ');
            foreach (var word in words.Skip(1)) result.Add(word, words[0]);
        }
        return result;
    }

    internal static bool HasEvidenceTerms(string field)
    {
        var terms = new Terms(field);
        return terms.Positive.Count + terms.Negative.Count > 0;
    }

    private sealed class Terms
    {
        internal readonly HashSet<string> Positive = new(StringComparer.Ordinal);
        internal readonly HashSet<string> Negative = new(StringComparer.Ordinal);
        internal readonly HashSet<(string Color, string Noun)> Colors = [];

        internal Terms(string input)
        {
            var text = input.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
            var terms = Positive;
            string? color = null;
            var run = new StringBuilder();
            void Add(string term)
            {
                terms.Add(term);
                if (color != null && terms == Positive) Colors.Add((color, term));
                color = term.EndsWith('色') ? term : null;
            }
            void Flush()
            {
                // Unknown Han phrases contribute overlapping bigrams rather than
                // individual characters occurring in unrelated words.
                if (run.Length == 1) Add(run.ToString());
                for (int i = 1; i < run.Length; i++) Add(run.ToString(i - 1, 2));
                run.Clear();
            }
            int end = 0;
            foreach (Match match in Tokens.Matches(text))
            {
                if (match.Index != end) Flush();
                end = match.Index + match.Length;
                var word = match.Value;
                if (!Vocabulary.TryGetValue(word, out var token) && word[0] >= 0x3400)
                {
                    run.Append(word);
                    continue;
                }
                Flush();
                if (!char.IsLetterOrDigit(word[0])) { terms = Positive; color = null; }
                else if (token == "NEG") { terms = Negative; color = null; }
                else if (token != "SKIP") Add(token ?? word);
            }
            Flush();
        }
    }

    internal static Field[] Compare(MediaProposal request, MediaObservation observation)
    {
        static Field Measure(string name, string value, string reported)
        {
            var wanted = new Terms(value);
            var actual = new Terms(reported == "未辨識" ? "" : reported);
            int hits = wanted.Positive.Count(actual.Positive.Contains) + wanted.Negative.Count(actual.Negative.Contains);
            bool conflict = wanted.Positive.Overlaps(actual.Negative) || wanted.Negative.Overlaps(actual.Positive)
                || wanted.Colors.Any(pair => !actual.Colors.Contains(pair) &&
                    actual.Colors.Any(other => pair.Noun == other.Noun && pair.Color != other.Color));
            return new(name, hits, wanted.Positive.Count + wanted.Negative.Count, conflict);
        }
        List<Field> fields = [Measure("subject", request.Subject, observation.Subject),
            Measure("scene", request.Scene, observation.Scene)];
        if (request.Action != null) fields.Add(Measure("action", request.Action, observation.Action));
        return fields.ToArray();
    }
}
