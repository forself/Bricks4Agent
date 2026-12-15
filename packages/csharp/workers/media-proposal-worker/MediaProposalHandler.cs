using System.Text.Json;
using WorkerSdk;

namespace MediaProposalWorker;

public sealed class MediaProposalHandler : ICapabilityHandler
{
    public string CapabilityId => "media.propose";

    public Task<(bool Success, string? ResultPayload, string? Error)> ExecuteAsync(
        string requestId, string route, string payload, string scope, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (route != "media_propose") return Failure("Expected route media_propose.");
        try
        {
            using var doc = JsonDocument.Parse(payload, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var args = doc.RootElement;
            if (args.ValueKind != JsonValueKind.Object) return Failure("Expected an object.");
            if (args.TryGetProperty("args", out var wrapped) || args.TryGetProperty("tool_args", out wrapped))
                args = wrapped;
            if (args.ValueKind != JsonValueKind.Object) return Failure("Expected an args object.");

            foreach (var property in args.EnumerateObject())
                if (property.Name is not ("kind" or "brief" or "seconds" or "subject" or "scene" or "action"))
                    return Failure("Unexpected proposal argument.");

            var kind = ReadText(args, "kind");
            if (kind is not ("image" or "video")) return Failure("kind must be image or video.");
            var brief = ReadText(args, "brief");
            if (string.IsNullOrWhiteSpace(brief) || brief.Length > 2000)
                return Failure("brief must contain 1-2000 characters.");
            if (args.TryGetProperty("seconds", out var seconds) || kind == "video")
            {
                if (seconds.ValueKind != JsonValueKind.Number || !seconds.TryGetInt32(out var n) || n is < 1 or > 10)
                    return Failure("seconds must be an integer from 1 to 10 for video.");
            }

            var draft = ProposalInterview.Ask(brief, kind == "video",
                ReadField(args, "subject"), ReadField(args, "scene"), ReadField(args, "action"));
            return Task.FromResult((true, (string?)JsonSerializer.Serialize(draft), (string?)null));
        }
        catch (JsonException)
        {
            return Failure("Invalid proposal JSON.");
        }
        catch (ArgumentException ex)
        {
            return Failure(ex.Message);
        }
    }

    private static string? ReadText(JsonElement args, string key)
    {
        if (!args.TryGetProperty(key, out var value)) return null;
        if (value.ValueKind != JsonValueKind.String) throw new ArgumentException($"{key} must be a string.");
        try { return value.GetString(); }
        catch (InvalidOperationException) { throw new ArgumentException($"{key} contains invalid Unicode."); }
    }

    private static string? ReadField(JsonElement args, string key)
    {
        var value = ReadText(args, key);
        if (value != null && !ProposalInterview.IsSingleLineField(value))
            throw new ArgumentException($"{key} must be a single line of at most 100 characters.");
        return value?.Trim();
    }

    private static Task<(bool, string?, string?)> Failure(string error) =>
        Task.FromResult((false, (string?)null, (string?)error));
}
