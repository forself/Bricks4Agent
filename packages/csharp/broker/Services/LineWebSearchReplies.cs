using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace Broker.Services;

// Reuse synthesis, never retrieval: the caller must supply fresh evidence each time.
internal sealed class LineWebSearchReplies : IDisposable
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 256 });
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1)).ToArray();
    private sealed record Source(string Url, string Title, string Snippet);

    internal async Task<string> AnswerAsync(string channel, string user, string query,
        IReadOnlyList<HighLevelQuerySearchResult> results, Func<string, CancellationToken, Task<string?>> summarize,
        CancellationToken ct)
    {
        var sources = results.Where(r => !string.IsNullOrWhiteSpace(r.Url) && IsCitable(r.Url.Trim()))
            .Select(r => new Source(r.Url.Trim(), r.Title.Trim(), r.Snippet.Trim()))
            .OrderBy(s => s.Url, StringComparer.Ordinal).ThenByDescending(s => s.Snippet.Length)
            .ThenBy(s => s.Snippet, StringComparer.Ordinal).ThenBy(s => s.Title, StringComparer.Ordinal)
            .DistinctBy(s => s.Url).Take(5).ToArray();
        if (sources.Length == 0) return FixedReply.Unavailable("沒有可引用的來源");

        var prompt = JsonSerializer.Serialize(new
        {
            question = query.Trim(),
            sources = sources.Select((s, i) => new { id = i + 1, s.Title, s.Snippet, s.Url })
        }, LineFactSlots.PromptJson);
        var digest = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { channel, user, prompt }));
        var key = Convert.ToHexString(digest);
        if (_cache.TryGetValue(key, out string? hit)) return hit!;
        var gate = _locks[digest[0] % _locks.Length];
        await gate.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue(key, out hit)) return hit!;
            var reply = LineFactSlots.Format(await summarize(prompt, ct), sources.Select(s => s.Url).ToArray());
            if (reply is null)
                return FixedReply.Unavailable("搜尋結果無法確認", sources[0].Url);
            _cache.Set(key, reply, new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(15)));
            return reply;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return FixedReply.Unavailable("搜尋處理失敗", sources[0].Url);
        }
        finally { gate.Release(); }
    }

    private static bool IsCitable(string url) =>
        url.Length is > 0 and <= 1500 && !url.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) &&
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" &&
        uri.UserInfo.Length == 0;

    public void Dispose()
    {
        _cache.Dispose();
        foreach (var gate in _locks) gate.Dispose();
    }
}
