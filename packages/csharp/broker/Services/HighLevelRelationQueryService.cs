using System.Text.RegularExpressions;

namespace Broker.Services;

public sealed class HighLevelRelationQueryService
{
    private static readonly string[] NearbyRelationKeywords =
    [
        "附近",
        "鄰近",
        "相鄰",
        "周邊",
        "nearby",
        "neighboring",
        "neighbouring",
        "adjacent",
        "bordering"
    ];

    private static readonly string[] AdministrativeRelationKeywords =
    [
        "行政區",
        "行政區劃",
        "行政區域",
        "區劃",
        "district",
        "districts",
        "county",
        "counties",
        "borough",
        "boroughs",
        "administrative division",
        "administrative divisions"
    ];

    private static readonly string[] AdministrativeEvidenceKeywords =
    [
        "行政區",
        "行政區劃",
        "行政區域",
        "區劃",
        "轄區",
        "區",
        "district",
        "districts",
        "county",
        "counties",
        "borough",
        "boroughs",
        "administrative division",
        "administrative divisions"
    ];

    private static readonly string[] NearbyEvidenceKeywords =
    [
        "nearby",
        "附近",
        "鄰近",
        "相鄰",
        "周邊",
        "毗鄰",
        "接壤",
        "neighboring",
        "neighbouring",
        "adjacent",
        "bordering"
    ];

    private static readonly string[] AdministrativeNameSuffixes =
    [
        "區",
        "縣",
        "市",
        "州",
        "省",
        "郡",
        "鎮",
        "鄉",
        "村",
        "City",
        "County",
        "District",
        "State",
        "Province",
        "Borough",
        "Town",
        "Village"
    ];

    private static readonly string[] NoiseTitleKeywords =
    [
        "機場",
        "機場站",
        "airport",
        "weather",
        "氣象",
        "天氣",
        "station",
        "車站",
        "youtube",
        "reddit"
    ];

    private static readonly HashSet<string> GenericAdministrativeTerms = new(StringComparer.OrdinalIgnoreCase)
    {
        "行政區",
        "行政區域",
        "行政區劃",
        "區劃",
        "district",
        "districts",
        "county",
        "counties",
        "borough",
        "boroughs"
    };

    private static readonly string[] ChineseAdministrativeNoiseFragments =
    [
        "行政區劃列表",
        "行政區列表",
        "附近景點",
        "機場",
        "車站",
        "天氣",
        "氣象",
        "影片",
        "討論區"
    ];

    private readonly HighLevelQueryToolMediator _queryToolMediator;

    // Preserve the existing construction contract without creating or calling a model client.
    public HighLevelRelationQueryService(
        HighLevelQueryToolMediator queryToolMediator,
        HighLevelLlmOptions highLevelLlmOptions,
        IHttpClientFactory httpClientFactory,
        ILogger<HighLevelRelationQueryService> logger)
    {
        _queryToolMediator = queryToolMediator;
    }

    public static bool TryExtractAdministrativeRelationQuery(string query, out HighLevelRelationQueryPlan plan)
    {
        plan = new HighLevelRelationQueryPlan();
        var trimmed = NormalizeWhitespace(query);
        if (string.IsNullOrWhiteSpace(trimmed))
            return false;

        var relationType = DetectRelationType(trimmed);
        if (relationType == null)
            return false;

        var subject = ExtractSubject(trimmed);
        if (string.IsNullOrWhiteSpace(subject))
            return false;

        // "附近" alone also occurs in unrelated queries such as "車站附近的餐廳".
        if (!AdministrativeRelationKeywords.Any(k => trimmed.Contains(k, StringComparison.OrdinalIgnoreCase)) &&
            !AdministrativeNameSuffixes.Any(s => subject.EndsWith(s, StringComparison.OrdinalIgnoreCase)))
            return false;

        plan = new HighLevelRelationQueryPlan
        {
            OriginalQuery = trimmed,
            RelationType = relationType,
            Subject = subject,
            WikipediaQueries = BuildWikipediaQueries(subject, relationType),
            WebFallbackQueries = BuildWebFallbackQueries(subject, relationType)
        };
        return true;
    }

    public async Task<HighLevelRelationQueryResult> TryAnswerAsync(
        string channel,
        string userId,
        string query,
        CancellationToken cancellationToken = default)
    {
        if (!TryExtractAdministrativeRelationQuery(query, out var plan))
            return HighLevelRelationQueryResult.NotHandled();

        if (!FixedReply.ValidSlot(plan.Subject))
            return BuildReply(plan, []);

        var evidence = new List<HighLevelRelationEvidenceItem>();

        foreach (var plannedQuery in plan.WikipediaQueries)
        {
            var wikipediaResult = await _queryToolMediator.SearchWikipediaAsync(channel, userId, plannedQuery, cancellationToken);
            if (!wikipediaResult.Success)
                continue;

            AddEvidence(evidence, plan.Subject, plan.RelationType, plannedQuery, wikipediaResult.Results);
        }

        if (evidence.Where(e => e.Score >= 10).Select(e => e.Url).Distinct(StringComparer.Ordinal).Count() < 2)
        {
            foreach (var plannedQuery in plan.WebFallbackQueries)
            {
                var searchResult = await _queryToolMediator.SearchWebAsync(channel, userId, plannedQuery, cancellationToken);
                if (!searchResult.Success)
                    continue;

                AddEvidence(evidence, plan.Subject, plan.RelationType, plannedQuery, searchResult.Results);
            }
        }

        return BuildReply(plan, evidence);
    }

    private static HighLevelRelationQueryResult BuildReply(
        HighLevelRelationQueryPlan plan, IEnumerable<HighLevelRelationEvidenceItem> evidence)
    {
        const string missing = "未提供";
        var nearby = plan.RelationType == "administrative_neighbor_relation";
        var type = nearby ? "相鄰行政區" : "行政區";
        var subject = FixedReply.ValidSlot(plan.Subject) ? plan.Subject : missing;

        // One citation slot: never attribute names from different documents to the same URL.
        var chosen = evidence
            .OrderByDescending(row => row.Score)
            .ThenByDescending(row => row.Names.Length)
            .ThenBy(row => row.Url, StringComparer.Ordinal)
            .ThenBy(row => string.Join("、", row.Names), StringComparer.Ordinal)
            .FirstOrDefault();

        var candidates = (chosen?.Names ?? []).Concat(Enumerable.Repeat(missing, 3)).Take(3);
        var reason = chosen == null ? "未取得可核對的候選名稱" : "僅列出來源提及的候選名稱";
        return new HighLevelRelationQueryResult
        {
            Handled = true,
            Reply = $"答案：{subject}的{type}候選是{string.Join("、", candidates)}。\n" +
                $"依據：{reason}。\n來源：{chosen?.Url ?? missing}",
            DecisionReason = "high-level relation query with fixed, single-source candidate slots"
        };
    }

    private static void AddEvidence(
        ICollection<HighLevelRelationEvidenceItem> evidence,
        string subject,
        string relationType,
        string plannedQuery,
        IReadOnlyList<HighLevelQuerySearchResult> results)
    {
        foreach (var result in results)
        {
            if (!CitationUrl.Valid(result.Url) || !HasStrongSubjectAssociation(subject, result))
                continue;

            if (evidence.Any(e => e.Url == result.Url && e.Title == result.Title && e.Snippet == result.Snippet))
                continue;

            var item = new HighLevelRelationEvidenceItem
            {
                Query = plannedQuery,
                Title = result.Title,
                Url = result.Url,
                Snippet = result.Snippet,
                Score = ScoreAdministrativeEvidence(subject, relationType, result)
            };
            if (!ShouldUseForTermExtraction(item)) continue;
            item.Names = ExtractAdministrativeTerms(subject, item, relationType == "administrative_neighbor_relation")
                .Where(FixedReply.ValidSlot)
                .Order(StringComparer.Ordinal)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(3).ToArray();
            if (item.Names.Length > 0) evidence.Add(item);
        }
    }

    private static string NormalizeWhitespace(string? text)
        => string.IsNullOrWhiteSpace(text)
            ? string.Empty
            : Regex.Replace(text.Trim(), @"\s+", " ");

    private static string? DetectRelationType(string query)
    {
        var hasNearby = NearbyRelationKeywords.Any(keyword => query.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        var hasAdministrative = AdministrativeRelationKeywords.Any(keyword => query.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        if (!hasNearby && !hasAdministrative)
            return null;

        return hasNearby
            ? "administrative_neighbor_relation"
            : "administrative_relation";
    }

    private static string ExtractSubject(string query)
    {
        if (TryMatchSubject(
                query,
                @"^(?<subject>.+?)\s+(nearby|neighboring|neighbouring|adjacent|bordering)\s+(administrative divisions?|districts?|counties?|boroughs?)$",
                out var englishNearbySubject))
        {
            return englishNearbySubject;
        }

        if (TryMatchSubject(
                query,
                @"^(?<subject>.+?)\s+(administrative divisions?|districts?|counties?|boroughs?)$",
                out var englishAdministrativeSubject))
        {
            return englishAdministrativeSubject;
        }

        var cleaned = query;
        foreach (var keyword in NearbyRelationKeywords.Concat(AdministrativeRelationKeywords).OrderByDescending(k => k.Length))
            cleaned = cleaned.Replace(keyword, "", StringComparison.OrdinalIgnoreCase);

        cleaned = Regex.Replace(cleaned, @"^(請問|請幫我查|幫我查|查一下)\s*", "", RegexOptions.IgnoreCase);
        cleaned = cleaned
            .Replace("有哪些", "", StringComparison.OrdinalIgnoreCase)
            .Replace("有哪些？", "", StringComparison.OrdinalIgnoreCase)
            .Replace("有哪些?", "", StringComparison.OrdinalIgnoreCase)
            .Replace("哪一些", "", StringComparison.OrdinalIgnoreCase)
            .Replace("的", "", StringComparison.OrdinalIgnoreCase)
            .Trim(' ', '？', '?', '，', ',', '。', ':', '：');

        return NormalizeWhitespace(cleaned);
    }

    private static bool TryMatchSubject(string input, string pattern, out string subject)
    {
        var match = Regex.Match(input, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (match.Success)
        {
            subject = NormalizeWhitespace(match.Groups["subject"].Value);
            return !string.IsNullOrWhiteSpace(subject);
        }

        subject = string.Empty;
        return false;
    }

    private static IReadOnlyList<string> BuildWikipediaQueries(string subject, string relationType)
    {
        var queries = new List<string>();
        var isAscii = subject.All(ch => ch <= 127);

        if (isAscii)
        {
            if (relationType == "administrative_neighbor_relation")
            {
                queries.Add($"{subject} administrative divisions");
                queries.Add($"{subject} neighboring administrative divisions");
                queries.Add($"{subject} bordering districts");
            }
            else
            {
                queries.Add($"{subject} administrative divisions");
                queries.Add($"{subject} districts");
                queries.Add($"{subject} borough county district list");
            }
        }
        else
        {
            if (relationType == "administrative_neighbor_relation")
            {
                queries.Add($"{subject} 行政區劃");
                queries.Add($"{subject} 鄰近 行政區");
                queries.Add($"{subject} 相鄰 行政區");
            }
            else
            {
                queries.Add($"{subject} 行政區劃");
                queries.Add($"{subject} 行政區");
                queries.Add($"{subject} 轄區");
            }
        }

        return queries.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static IReadOnlyList<string> BuildWebFallbackQueries(string subject, string relationType)
    {
        var queries = new List<string>();
        var isAscii = subject.All(ch => ch <= 127);

        if (isAscii)
        {
            if (relationType == "administrative_neighbor_relation")
            {
                queries.Add($"{subject} nearby administrative divisions");
                queries.Add($"{subject} neighboring districts");
            }
            else
            {
                queries.Add($"{subject} administrative divisions");
                queries.Add($"{subject} districts list");
            }
        }
        else
        {
            if (relationType == "administrative_neighbor_relation")
            {
                queries.Add($"{subject} 附近 行政區");
                queries.Add($"{subject} 鄰近 行政區");
            }
            else
            {
                queries.Add($"{subject} 行政區劃");
                queries.Add($"{subject} 行政區 名單");
            }
        }

        return queries.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static int ScoreAdministrativeEvidence(string subject, string relationType, HighLevelQuerySearchResult result)
    {
        var merged = $"{result.Title}\n{result.Snippet}";
        var score = 4; // AddEvidence already requires the subject in the title or snippet.
        var isNeighborQuery = string.Equals(relationType, "administrative_neighbor_relation", StringComparison.OrdinalIgnoreCase);

        var host = new Uri(result.Url).Host;
        if (host == "wikipedia.org" || host.EndsWith(".wikipedia.org", StringComparison.OrdinalIgnoreCase))
            score += 6;

        if (host.Split('.').Contains("gov", StringComparer.OrdinalIgnoreCase))
        {
            score += 3;
        }

        if (AdministrativeEvidenceKeywords.Any(keyword => merged.Contains(keyword, StringComparison.OrdinalIgnoreCase)))
            score += 4;

        if (NearbyEvidenceKeywords.Any(keyword => merged.Contains(keyword, StringComparison.OrdinalIgnoreCase)))
            score += 4;

        if (result.Title.Contains(subject, StringComparison.OrdinalIgnoreCase))
            score += 3;

        var isAdminListPage = merged.Contains("list of administrative divisions", StringComparison.OrdinalIgnoreCase) ||
                              merged.Contains("行政區劃", StringComparison.OrdinalIgnoreCase);
        if (isAdminListPage)
            score += isNeighborQuery ? 2 : 5;

        if (merged.Contains("People also ask", StringComparison.OrdinalIgnoreCase))
            score -= 3;

        return score;
    }

    private static IEnumerable<string> ExtractAdministrativeTerms(
        string subject, HighLevelRelationEvidenceItem item, bool nearbyOnly)
    {
        var sentences = Regex.Split($"{item.Title}\n{item.Snippet}", @"[。！？；.!?;\r\n]+");
        foreach (var sentence in sentences)
        {
            if (nearbyOnly && (!NearbyEvidenceKeywords.Any(keyword =>
                sentence.Contains(keyword, StringComparison.OrdinalIgnoreCase)) ||
                Regex.IsMatch(sentence, @"並非|沒有|不相鄰|不接壤|不毗鄰|\bnot\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
                continue;

            // Remove the subject and list introductions before matching short CJK place names.
            var text = sentence.Replace(subject, " ", StringComparison.OrdinalIgnoreCase);
            text = Regex.Replace(text,
                @"行政區劃|行政區域|行政區|市轄區|轄區|直轄市|現轄|下轄|管轄|包括|包含|分為|分別為|附近|鄰近|相鄰|周邊|毗鄰|接壤|以及|等|與|(?<=[區縣市州省郡鎮鄉村])和|的|有|為|是", " ");
            foreach (var term in ExtractAdministrativeTermsFromText(text))
            {
                if (!term.Equals(subject, StringComparison.OrdinalIgnoreCase))
                    yield return term;
            }
        }
    }

    private static bool ShouldUseForTermExtraction(HighLevelRelationEvidenceItem item)
    {
        if (item.Score < 8)
            return false;

        var merged = $"{item.Title}\n{item.Snippet}";
        if (!AdministrativeEvidenceKeywords.Any(keyword => merged.Contains(keyword, StringComparison.OrdinalIgnoreCase)) &&
            !NearbyEvidenceKeywords.Any(keyword => merged.Contains(keyword, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return !NoiseTitleKeywords.Any(keyword => item.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<string> ExtractAdministrativeTermsFromText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            yield break;

        foreach (var suffix in AdministrativeNameSuffixes)
        {
            var pattern = suffix.All(ch => ch <= 127)
                ? $@"\b([A-Z][A-Za-z]+(?: [A-Z][A-Za-z]+)* {Regex.Escape(suffix)})\b"
                : $@"(?<![\p{{IsCJKUnifiedIdeographs}}])([\p{{IsCJKUnifiedIdeographs}}]{{1,4}}{Regex.Escape(suffix)})(?![\p{{IsCJKUnifiedIdeographs}}])";

            foreach (Match match in Regex.Matches(text, pattern))
            {
                var value = match.Groups[1].Value.Trim();
                if (IsReasonableAdministrativeTerm(value) && !GenericAdministrativeTerms.Contains(value))
                {
                    yield return value;
                }
            }
        }
    }

    private static bool HasStrongSubjectAssociation(string subject, HighLevelQuerySearchResult result)
    {
        return result.Title.Contains(subject, StringComparison.OrdinalIgnoreCase) ||
               result.Snippet.Contains(subject, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsReasonableAdministrativeTerm(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var trimmed = value.Trim();
        if (trimmed.Length > 20)
            return false;

        var isMostlyCjk = trimmed.All(ch => ch >= 0x2E80 && ch <= 0x9FFF);
        if (isMostlyCjk)
        {
            var hasAdminSuffix = AdministrativeNameSuffixes.Any(s =>
                s.Length == 1 && trimmed.EndsWith(s, StringComparison.Ordinal));
            var maxLen = hasAdminSuffix ? 10 : 8;
            if (trimmed.Length > maxLen)
                return false;
        }

        if (trimmed.Any(ch => char.IsWhiteSpace(ch)) && trimmed.Length > 40)
            return false;

        if (ChineseAdministrativeNoiseFragments.Any(fragment => trimmed.Contains(fragment, StringComparison.Ordinal)))
            return false;

        return !trimmed.Contains('的') &&
               !trimmed.Contains('位') &&
               !trimmed.Contains('與') &&
               !trimmed.Contains('，') &&
               !trimmed.Contains(',') &&
               !trimmed.Contains('。') &&
               !trimmed.Contains('.');
    }
}

public sealed class HighLevelRelationQueryPlan
{
    public string OriginalQuery { get; set; } = string.Empty;
    public string RelationType { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    public IReadOnlyList<string> WikipediaQueries { get; set; } = Array.Empty<string>();
    public IReadOnlyList<string> WebFallbackQueries { get; set; } = Array.Empty<string>();
}

public sealed class HighLevelRelationQueryResult
{
    public bool Handled { get; set; }
    public string Reply { get; set; } = string.Empty;
    public string DecisionReason { get; set; } = string.Empty;

    public static HighLevelRelationQueryResult NotHandled()
        => new()
        {
            Handled = false
        };
}

public sealed class HighLevelRelationEvidenceItem
{
    public string Query { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string Snippet { get; set; } = string.Empty;
    public int Score { get; set; }
    internal string[] Names { get; set; } = [];
}
