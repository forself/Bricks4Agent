using System.Text.Json;
using BrokerCore.Contracts;
using BrokerCore.Contracts.Transport;
using BrokerCore.Services;

namespace Broker.Services;

public sealed class HighLevelQueryToolMediator
{
    private const string GoogleToolId = "web.search.google";
    private const string DuckDuckGoToolId = "web.search.duckduckgo";
    private const string WikipediaToolId = "knowledge.wikipedia.search";
    private const string TransportToolId = "transport.query";

    private readonly IToolSpecRegistry _toolSpecRegistry;
    private readonly IExecutionDispatcher _dispatcher;
    private readonly ILogger<HighLevelQueryToolMediator> _logger;

    public HighLevelQueryToolMediator(
        IToolSpecRegistry toolSpecRegistry,
        IExecutionDispatcher dispatcher,
        ILogger<HighLevelQueryToolMediator> logger)
    {
        _toolSpecRegistry = toolSpecRegistry;
        _dispatcher = dispatcher;
        _logger = logger;
    }

    public async Task<HighLevelQueryToolResult> SearchWebAsync(
        string channel,
        string userId,
        string query,
        CancellationToken cancellationToken = default,
        bool includeWikipedia = false)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return HighLevelQueryToolResult.Fail(
                "請在 search 後面提供要查詢的關鍵字，例如：search 台北天氣",
                "search_query_missing");
        }

        string[] providers = includeWikipedia
            ? [GoogleToolId, DuckDuckGoToolId, WikipediaToolId]
            : [GoogleToolId, DuckDuckGoToolId];
        var hadEmptyResponse = false;
        foreach (var provider in providers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = provider == WikipediaToolId
                ? await SearchWikipediaAsync(channel, userId, query, cancellationToken)
                : await SearchWebWithToolAsync(provider, query);
            if (result.Success && result.Results.Count > 0)
                return result;
            hadEmptyResponse |= result.Success;
            _logger.LogInformation("No usable search results from {Provider}: {Reason}", provider, result.Error ?? "empty_results");
        }

        return hadEmptyResponse
            ? HighLevelQueryToolResult.Fail("這次搜尋沒有取得可引用的結果，無法確認答案。可以改用更具體的關鍵字或稍後再試。", "search_no_evidence")
            : HighLevelQueryToolResult.Fail("目前無法連上可用的搜尋服務，請稍後再試。", "search_unavailable");
    }

    public Task<HighLevelQueryToolResult> SearchWikipediaAsync(
        string channel,
        string userId,
        string query,
        CancellationToken cancellationToken = default)
    {
        _ = channel;
        _ = userId;
        _ = cancellationToken;

        if (string.IsNullOrWhiteSpace(query))
        {
            return Task.FromResult(HighLevelQueryToolResult.Fail(
                "請在 Wikipedia 查詢後面提供關鍵字。",
                "wikipedia_query_missing"));
        }

        return SearchReadOnlyToolAsync(
            WikipediaToolId,
            query,
            locale: "zh-TW",
            limit: 5,
            safeMode: null,
            unavailableMessage: "目前無法使用 Wikipedia 查詢。",
            bindingUnavailableMessage: "目前無法使用 broker-mediated Wikipedia 查詢路徑。",
            dispatchFailurePrefix: "Wikipedia 查詢失敗：");
    }

    public Task<HighLevelQueryToolResult> SearchRailAsync(
        string channel,
        string userId,
        string query,
        CancellationToken cancellationToken = default)
        => SearchTransportAsync(channel, userId, "rail", query, cancellationToken);

    public Task<HighLevelQueryToolResult> SearchHsrAsync(
        string channel,
        string userId,
        string query,
        CancellationToken cancellationToken = default)
        => SearchTransportAsync(channel, userId, "hsr", query, cancellationToken);

    public Task<HighLevelQueryToolResult> SearchBusAsync(
        string channel,
        string userId,
        string query,
        CancellationToken cancellationToken = default)
        => SearchTransportAsync(channel, userId, "bus", query, cancellationToken);

    public Task<HighLevelQueryToolResult> SearchFlightAsync(
        string channel,
        string userId,
        string query,
        CancellationToken cancellationToken = default)
        => SearchTransportAsync(channel, userId, "flight", query, cancellationToken);

    private Task<HighLevelQueryToolResult> SearchWebWithToolAsync(string toolId, string query)
        => SearchReadOnlyToolAsync(
            toolId,
            query,
            locale: "zh-TW",
            limit: 5,
            safeMode: "moderate",
            unavailableMessage: "目前無法使用網路搜尋。",
            bindingUnavailableMessage: "目前無法使用 broker-mediated web search route。",
            dispatchFailurePrefix: "網路搜尋失敗：");

    private async Task<HighLevelQueryToolResult> SearchReadOnlyToolAsync(
        string toolId,
        string query,
        string locale,
        int limit,
        string? safeMode,
        string unavailableMessage,
        string bindingUnavailableMessage,
        string dispatchFailurePrefix)
    {
        var spec = _toolSpecRegistry.Get(toolId);
        if (spec == null || !string.Equals(spec.Status, "active", StringComparison.OrdinalIgnoreCase))
        {
            return HighLevelQueryToolResult.Fail(unavailableMessage, "tool_spec_unavailable");
        }

        var binding = spec.CapabilityBindings.FirstOrDefault(candidate =>
            string.Equals(candidate.CapabilityId, toolId, StringComparison.OrdinalIgnoreCase));
        if (binding == null || !binding.Registered || string.IsNullOrWhiteSpace(binding.Route))
        {
            return HighLevelQueryToolResult.Fail(bindingUnavailableMessage, "tool_binding_unavailable");
        }

        var args = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["query"] = query,
            ["locale"] = locale,
            ["limit"] = limit
        };
        if (!string.IsNullOrWhiteSpace(safeMode))
            args["safe_mode"] = safeMode;

        ApprovedRequest.WarnIfBypass();
        var approvedRequest = new ApprovedRequest
        {
            RequestId = $"hlq_{Guid.NewGuid():N}"[..18],
            CapabilityId = binding.CapabilityId,
            Route = binding.Route,
            PrincipalId = "system:high-level-coordinator",
            TaskId = "global",
            SessionId = "high-level-query",
            Scope = "{}",
            Payload = JsonSerializer.Serialize(new
            {
                route = binding.Route,
                args
            })
        };

        var executionResult = await _dispatcher.DispatchAsync(approvedRequest);
        if (!executionResult.Success || string.IsNullOrWhiteSpace(executionResult.ResultPayload))
        {
            var error = executionResult.ErrorMessage ?? "tool_dispatch_failed";
            _logger.LogWarning("High-level read-only tool {ToolId} failed: {Error}", toolId, error);
            return HighLevelQueryToolResult.Fail($"{dispatchFailurePrefix}{error}", "tool_dispatch_failed");
        }

        try
        {
            using var doc = JsonDocument.Parse(executionResult.ResultPayload);
            var engine = doc.RootElement.TryGetProperty("engine", out var engineNode)
                ? engineNode.GetString() ?? toolId
                : toolId;
            var returnedQuery = doc.RootElement.TryGetProperty("query", out var queryNode)
                ? queryNode.GetString() ?? query
                : query;

            var items = new List<HighLevelQuerySearchResult>();
            if (doc.RootElement.TryGetProperty("results", out var resultsNode) &&
                resultsNode.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in resultsNode.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var title = item.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                    var snippet = item.TryGetProperty("snippet", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
                    var url = item.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
                    if ((string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(snippet)) ||
                        !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
                        continue;
                    // Google /goto tokens identify a search session, not a citable document.
                    if (uri.Host is "www.google.com" or "google.com" or "www.google.com.tw" or "google.com.tw"
                        && uri.AbsolutePath is "/goto" or "/url")
                    {
                        var parameters = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query);
                        if (!parameters.TryGetValue("url", out var dest) && !parameters.TryGetValue("q", out dest)) continue;
                        var target = dest.ToString();
                        if (!Uri.TryCreate(target, UriKind.Absolute, out var direct) || direct.Scheme is not ("https" or "http"))
                            continue;
                        url = direct.AbsoluteUri;
                    }
                    items.Add(new HighLevelQuerySearchResult
                    {
                        Rank = item.TryGetProperty("rank", out var rankNode) && rankNode.TryGetInt32(out var rank)
                            ? rank
                            : items.Count + 1,
                        Title = title ?? string.Empty,
                        Url = url!,
                        Snippet = snippet ?? string.Empty
                    });
                }
            }

            return new HighLevelQueryToolResult
            {
                Success = true,
                Reply = BuildSearchReply(engine, returnedQuery, items),
                ToolId = toolId,
                Engine = engine,
                Results = items
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to parse high-level query tool result for {ToolId}", toolId);
            return HighLevelQueryToolResult.Fail("查詢結果解析失敗。", "tool_result_parse_failed");
        }
    }

    private async Task<HighLevelQueryToolResult> SearchTransportAsync(
        string channel,
        string userId,
        string transportMode,
        string query,
        CancellationToken cancellationToken = default)
    {
        _ = userId;
        _ = cancellationToken;

        if (string.IsNullOrWhiteSpace(query))
        {
            return HighLevelQueryToolResult.Fail(
                "請提供更完整的查詢條件，例如：?rail 板橋 高雄 明天上午",
                "transport_query_missing");
        }

        var spec = _toolSpecRegistry.Get(TransportToolId);
        if (spec == null || !string.Equals(spec.Status, "active", StringComparison.OrdinalIgnoreCase))
        {
            return HighLevelQueryToolResult.Fail("目前無法使用交通查詢。", "transport_tool_unavailable");
        }

        var binding = spec.CapabilityBindings.FirstOrDefault(candidate =>
            string.Equals(candidate.CapabilityId, TransportToolId, StringComparison.OrdinalIgnoreCase));
        if (binding == null || !binding.Registered || string.IsNullOrWhiteSpace(binding.Route))
        {
            return HighLevelQueryToolResult.Fail(
                "目前無法使用 broker-mediated 交通查詢路徑。",
                "transport_binding_unavailable");
        }

        var approvedRequest = new ApprovedRequest
        {
            RequestId = $"hlt_{Guid.NewGuid():N}"[..18],
            CapabilityId = binding.CapabilityId,
            Route = binding.Route,
            PrincipalId = "system:high-level-coordinator",
            TaskId = "global",
            SessionId = "high-level-query",
            Scope = "{}",
            Payload = JsonSerializer.Serialize(new
            {
                route = binding.Route,
                args = new
                {
                    transport_mode = transportMode,
                    user_query = query,
                    locale = "zh-TW",
                    channel
                }
            })
        };

        var executionResult = await _dispatcher.DispatchAsync(approvedRequest);
        if (!executionResult.Success || string.IsNullOrWhiteSpace(executionResult.ResultPayload))
        {
            var error = executionResult.ErrorMessage ?? "transport_tool_dispatch_failed";
            _logger.LogWarning("High-level transport search failed for {Mode}: {Error}", transportMode, error);
            return HighLevelQueryToolResult.Fail($"交通查詢失敗：{error}", "transport_tool_dispatch_failed");
        }

        try
        {
            var transportResponse = JsonSerializer.Deserialize<TransportQueryResponse>(executionResult.ResultPayload);
            if (transportResponse == null)
                throw new InvalidOperationException("transport response deserialized to null");

            var items = new List<HighLevelQuerySearchResult>();
            if (transportResponse.ResultTypeValue == TransportResultType.FinalAnswer)
            {
                var rank = 1;
                foreach (var record in transportResponse.Records)
                {
                    items.Add(new HighLevelQuerySearchResult
                    {
                        Rank = rank++,
                        Title = record.GetValueOrDefault("title")?.ToString() ?? string.Empty,
                        Snippet = record.GetValueOrDefault("snippet")?.ToString() ?? string.Empty
                    });
                }
            }

            return new HighLevelQueryToolResult
            {
                Success = true,
                Reply = FixedReply.Transport(transportMode, transportResponse),
                ToolId = TransportToolId,
                Engine = transportMode,
                Results = items
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to parse high-level transport result for {Mode}", transportMode);
            return HighLevelQueryToolResult.Fail("交通查詢結果解析失敗。", "transport_result_parse_failed");
        }
    }

    internal static string BuildSearchReply(
        string engine,
        string query,
        IReadOnlyList<HighLevelQuerySearchResult> results)
    {
        if (results.Count == 0)
            return FixedReply.Unavailable("沒有找到任何可用結果 請調整關鍵詞或改用英文搜尋");
        var first = results.OrderBy(r => r.Rank).ThenBy(r => r.Url, StringComparer.Ordinal).First();
        var name = engine.ToLowerInvariant() switch
        {
            GoogleToolId or "google" => "Google",
            DuckDuckGoToolId or "duckduckgo" => "DuckDuckGo",
            WikipediaToolId or "wikipedia" => "Wikipedia",
            _ => "搜尋工具"
        };
        return FixedReply.Fact(name, "搜尋候選數", $"{results.Count} 筆", first.Url);
    }

    internal static string BuildTransportReply(
        string mode,
        string query,
        IReadOnlyList<HighLevelQuerySearchResult> results,
        string sources,
        string retrievedAt)
    {
        var lines = new List<string>
        {
            $"交通查詢：{mode} / {query}"
        };

        if (!string.IsNullOrWhiteSpace(retrievedAt))
            lines.Add($"查詢時間：{retrievedAt}");
        if (!string.IsNullOrWhiteSpace(sources))
            lines.Add($"來源：{sources}");

        lines.Add(string.Empty);

        if (results.Count == 0)
        {
            lines.Add("沒有找到任何可用結果。");
            lines.Add("你可以改用更完整的查詢條件，例如：");
            lines.Add("?rail 台北 台中 今天 18:00");
            return string.Join('\n', lines);
        }

        foreach (var result in results)
        {
            lines.Add($"{result.Rank}. {result.Title}");
            if (!string.IsNullOrWhiteSpace(result.Snippet))
                lines.Add(result.Snippet);
            if (!string.IsNullOrWhiteSpace(result.Url))
                lines.Add(result.Url);
            lines.Add(string.Empty);
        }

        return string.Join('\n', lines.Where(line => line != null));
    }

    private static List<HighLevelQuerySearchResult> ParseTdxTimetableResult(JsonElement tdxNode)
    {
        var items = new List<HighLevelQuerySearchResult>();

        var listNode = tdxNode.TryGetProperty("trains", out var trainsNode) && trainsNode.ValueKind == JsonValueKind.Array
            ? trainsNode
            : tdxNode.TryGetProperty("flights", out var flightsNode) && flightsNode.ValueKind == JsonValueKind.Array
                ? flightsNode
                : tdxNode.TryGetProperty("buses", out var busesNode) && busesNode.ValueKind == JsonValueKind.Array
                    ? busesNode
                    : default;

        if (listNode.ValueKind != JsonValueKind.Array)
            return items;

        var isFlight = tdxNode.TryGetProperty("flights", out _);
        var isBus = tdxNode.TryGetProperty("buses", out _);
        var rank = 1;

        foreach (var entry in listNode.EnumerateArray())
        {
            string title;
            string snippet;

            if (isFlight)
            {
                var flightNo = entry.TryGetProperty("flight_no", out var fnNode) ? fnNode.GetString() ?? string.Empty : string.Empty;
                var departure = entry.TryGetProperty("departure_time", out var depNode) ? depNode.GetString() ?? string.Empty : string.Empty;
                var arrival = entry.TryGetProperty("arrival_time", out var arrNode) ? arrNode.GetString() ?? string.Empty : string.Empty;
                var status = entry.TryGetProperty("status", out var stNode) ? stNode.GetString() ?? string.Empty : string.Empty;
                title = $"航班 {flightNo}";
                snippet = string.IsNullOrWhiteSpace(status)
                    ? $"{departure} 起飛 / {arrival} 抵達"
                    : $"{departure} 起飛 / {arrival} 抵達（{status}）";
            }
            else if (isBus)
            {
                var routeName = entry.TryGetProperty("route_name", out var routeNode) ? routeNode.GetString() ?? string.Empty : string.Empty;
                var stopName = entry.TryGetProperty("stop_name", out var stopNode) ? stopNode.GetString() ?? string.Empty : string.Empty;
                var direction = entry.TryGetProperty("direction", out var directionNode) ? directionNode.GetString() ?? string.Empty : string.Empty;
                var estimateMinutes = entry.TryGetProperty("estimate_minutes", out var etaNode) && etaNode.TryGetInt32(out var eta)
                    ? eta
                    : -1;
                var stopStatus = entry.TryGetProperty("stop_status", out var statusNode) && statusNode.TryGetInt32(out var busStatus)
                    ? busStatus
                    : -1;
                title = string.IsNullOrWhiteSpace(routeName) ? "公車" : $"公車 {routeName}";
                snippet = estimateMinutes >= 0
                    ? $"{stopName} / 約 {estimateMinutes} 分鐘"
                    : $"{stopName} / {FormatBusStopStatus(stopStatus)}";
                if (!string.IsNullOrWhiteSpace(direction))
                    snippet = $"{snippet}（{direction}）";
            }
            else
            {
                var trainNo = entry.TryGetProperty("train_no", out var noNode) ? noNode.GetString() ?? string.Empty : string.Empty;
                var trainType = entry.TryGetProperty("train_type", out var typeNode) ? typeNode.GetString() ?? string.Empty : string.Empty;
                var departure = entry.TryGetProperty("departure_time", out var depNode) ? depNode.GetString() ?? string.Empty : string.Empty;
                var arrival = entry.TryGetProperty("arrival_time", out var arrNode) ? arrNode.GetString() ?? string.Empty : string.Empty;
                title = string.IsNullOrWhiteSpace(trainType) ? $"車次 {trainNo}" : $"{trainType} {trainNo}";
                snippet = $"{departure} 發車 / {arrival} 抵達";
            }

            items.Add(new HighLevelQuerySearchResult
            {
                Rank = rank++,
                Title = title,
                Snippet = snippet
            });
        }

        return items;
    }

    internal static string BuildTdxTimetableReply(
        string mode,
        string query,
        JsonElement tdxNode,
        string sources,
        string retrievedAt)
    {
        var origin = tdxNode.TryGetProperty("origin", out var origNode) ? origNode.GetString() ?? string.Empty : string.Empty;
        var destination = tdxNode.TryGetProperty("destination", out var destNode) ? destNode.GetString() ?? string.Empty : string.Empty;
        var date = tdxNode.TryGetProperty("date", out var dateNode) ? dateNode.GetString() ?? string.Empty : string.Empty;
        var trainCount = tdxNode.TryGetProperty("train_count", out var countNode) && countNode.TryGetInt32(out var count) ? count : 0;

        var isFlight = tdxNode.TryGetProperty("flights", out _);
        var isBus = tdxNode.TryGetProperty("buses", out _);
        var itemCount = isFlight
            ? (tdxNode.TryGetProperty("flight_count", out var flightCountNode) && flightCountNode.TryGetInt32(out var fc) ? fc : 0)
            : isBus
                ? (tdxNode.TryGetProperty("bus_count", out var busCountNode) && busCountNode.TryGetInt32(out var bc) ? bc : 0)
                : trainCount;

        var modeLabel = mode switch
        {
            "rail" => "台鐵",
            "hsr" => "高鐵",
            "bus" => "公車",
            "flight" => "航班",
            _ => mode
        };

        var lines = new List<string>
        {
            !string.IsNullOrWhiteSpace(origin) || !string.IsNullOrWhiteSpace(destination)
                ? $"{modeLabel}查詢：{origin} → {destination}（{date}）"
                : $"{modeLabel}查詢：{query}",
            $"共 {itemCount} 筆，來源：{sources}"
        };

        if (!string.IsNullOrWhiteSpace(retrievedAt))
            lines.Add($"查詢時間：{retrievedAt}");

        lines.Add(string.Empty);

        var items = ParseTdxTimetableResult(tdxNode);
        if (items.Count == 0)
        {
            lines.Add("目前沒有取得可用結果。");
            return string.Join('\n', lines);
        }

        foreach (var item in items.Take(15))
        {
            lines.Add($"  {item.Title}  {item.Snippet}");
        }

        if (itemCount > 15)
            lines.Add($"...（還有 {itemCount - 15} 筆）");

        return string.Join('\n', lines);
    }

    private static string FormatBusStopStatus(int stopStatus)
        => stopStatus switch
        {
            0 => "正常進站",
            1 => "尚未發車",
            2 => "交管不停靠",
            3 => "末班已過",
            4 => "今日未營運",
            _ => "狀態未知"
        };
}

public sealed class HighLevelQueryToolResult
{
    public bool Success { get; set; }
    public string Reply { get; set; } = string.Empty;
    public string? Error { get; set; }
    public string ToolId { get; set; } = string.Empty;
    public string Engine { get; set; } = string.Empty;
    public IReadOnlyList<HighLevelQuerySearchResult> Results { get; set; } = Array.Empty<HighLevelQuerySearchResult>();

    public static HighLevelQueryToolResult Fail(string reply, string error)
        => new()
        {
            Success = false,
            Reply = reply,
            Error = error
        };
}

public sealed class HighLevelQuerySearchResult
{
    public int Rank { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string Snippet { get; set; } = string.Empty;
}
