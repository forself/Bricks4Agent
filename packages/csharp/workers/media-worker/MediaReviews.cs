using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BrokerCore.Contracts;

namespace MediaWorker;

internal sealed class MediaReviews(HttpClient comfy, HttpClient reviewer, string model,
    string ffmpegPath, CancellationToken stopping)
{
    internal const string DefaultModel = BrokerCore.Services.LlmProxyOptions.DefaultOllamaModel;
    static readonly string[] Fields = ["subject", "scene", "action"];
    internal static readonly object Failed = new { status = "failed", error = "review_failed" };
    static readonly object Reviewing = new { status = "running", phase = "reviewing" };
    readonly SemaphoreSlim inference = new(1);
    readonly Dictionary<(Guid, Guid), (object Result, DateTime Expires)> entries = [];
    int pending;

    internal bool TryGet((Guid, Guid) key, out object result)
    {
        lock (entries) {
            if (entries.TryGetValue(key, out var entry) && entry.Expires > DateTime.UtcNow) {
                result = entry.Result;
                return true;
            }
            result = Failed;
            return false;
        }
    }

    internal object Start((Guid, Guid) key, string file, bool video, long? generationMs)
    {
        // Recheck after /history: concurrent polls can discover the same output together.
        lock (entries) {
            if (TryGet(key, out var current)) return current;
            var now = DateTime.UtcNow;
            foreach (var expired in entries.Where(e => e.Value.Expires <= now).Select(e => e.Key).ToArray())
                entries.Remove(expired);
            if (entries.Count >= 256) return Failed;
            if (pending >= 4) {
                entries[key] = (Failed, now.AddHours(1));
                return Failed;
            }
            entries[key] = (Reviewing, DateTime.MaxValue);
            pending++;
            // The SDK request ends immediately. Only worker shutdown or the review deadline cancels inference.
            _ = Task.Run(async () => {
                object result;
                try {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                    timeout.CancelAfter(TimeSpan.FromMinutes(6));
                    await inference.WaitAsync(timeout.Token);
                    try {
                        var review = await Describe(file, video, timeout.Token);
                        result = new { status = "completed", artifact = "b4a/" + file,
                            mime_type = video ? "video/webm" : "image/png", generation_ms = generationMs, review };
                    } finally { inference.Release(); }
                } catch (Exception) {
                    // Never forward an engine exception, media bytes, model output or file name on failure.
                    result = Failed;
                }
                lock (entries) {
                    entries[key] = (result, DateTime.UtcNow.AddHours(1));
                    pending--;
                }
            });
            return Reviewing;
        }
    }

    async Task<object> Describe(string file, bool video, CancellationToken ct)
    {
        if (comfy.BaseAddress?.Host != "127.0.0.1" || reviewer.BaseAddress != ReviewPipeHandler.Address ||
            model != DefaultModel) throw new InvalidDataException();

        using var response = await comfy.GetAsync($"view?filename={Uri.EscapeDataString(file)}&subfolder=b4a&type=output",
            HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode != HttpStatusCode.OK) throw new InvalidDataException();
        await response.Content.LoadIntoBufferAsync(32 * 1024 * 1024, ct);
        var source = await response.Content.ReadAsByteArrayAsync(ct);
        var hash = Convert.ToHexStringLower(SHA256.HashData(source));
        var images = await ReviewFrames.Extract(ffmpegPath, source, video, ct);

        using var chat = await ReviewPipeHandler.Review(reviewer, video, images, ct);
        chat.EnsureSuccessStatusCode();
        var reply = await chat.Content.ReadFromJsonAsync<JsonObject>(ct);
        if (reply?["done"]?.GetValue<bool>() != true || reply["done_reason"]?.ToString() == "length" ||
            reply["message"]?["content"]?.GetValue<string>() is not string content) throw new InvalidDataException();

        // Validate the wire order and decoded values, even if the model ignored the schema.
        using var doc = JsonDocument.Parse(content, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 1 });
        var data = doc.RootElement;
        if (data.ValueKind != JsonValueKind.Object || !data.EnumerateObject().Select(p => p.Name).SequenceEqual(Fields))
            throw new InvalidDataException();
        var observation = new MediaObservation(Phrase(data, "subject"), Phrase(data, "scene"), Phrase(data, "action"));
        if (!observation.ValidFor(video ? "video" : "image")) throw new InvalidDataException();
        return new { description = observation.Description, model, source_sha256 = hash, frame_count = images.Length };
    }

    static string Phrase(JsonElement data, string key)
    {
        var text = data.GetProperty(key).GetString();
        if (text is not { Length: >= 1 and <= 100 }) throw new InvalidDataException();
        // The shared contract allows signs and parentheses in names, but not as list markers here.
        if (Regex.IsMatch(text.Normalize(NormalizationForm.FormKC),
            @"(?:^| )(?:[-+] |\(?\d+\)|(?:主體|場景|動作|subject|scene|action)(?:[是為 ]|$))|^(?:這是一|畫面中有|圖中有)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) throw new InvalidDataException();
        return text is "無" or "未知" or "不明" or "不確定" or "無法辨識" ? "未辨識" : text;
    }
}
