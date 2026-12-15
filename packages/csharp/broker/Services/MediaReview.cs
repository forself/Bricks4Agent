using System.Security.Cryptography;
using System.Text.Json.Nodes;
using BrokerCore.Contracts;

namespace Broker.Services;

// The worker supplies observations, never a score or threshold. Bind them to the open
// source used by the converter, not to a filename or the subsequently encoded MP4/JPEG.
public sealed class MediaReview
{
    public MediaObservation Observation { get; }
    public string Description => Observation.Description;
    public string Model { get; }
    public string SourceSha256 { get; }
    public int FrameCount { get; }
    public string Kind { get; }

    private MediaReview(string kind, MediaObservation observation, string model, string sourceSha256, int frameCount)
        => (Kind, Observation, Model, SourceSha256, FrameCount) = (kind, observation, model, sourceSha256, frameCount);

    internal static async Task<MediaReview?> BindAsync(string kind, JsonNode? review, Stream source, CancellationToken ct)
    {
        if (review is not JsonObject { Count: 4 } obj ||
            obj["description"] is not JsonValue text || !text.TryGetValue<string>(out var description) ||
            description == null || MediaObservation.Parse(description, kind) is not { } observation ||
            obj["model"] is not JsonValue name || !name.TryGetValue<string>(out var model) ||
            string.IsNullOrWhiteSpace(model) || model.Length > 128 || model.Any(char.IsControl) ||
            obj["frame_count"] is not JsonValue count || !count.TryGetValue<int>(out var frames) ||
            !(kind == "image" && frames == 1 || kind == "video" && frames is >= 3 and <= 12) ||
            obj["source_sha256"] is not JsonValue sha || !sha.TryGetValue<string>(out var expected) ||
            expected is not { Length: 64 }) return null;

        source.Position = 0;
        var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(source, ct));
        source.Position = 0;
        return actual.Equals(expected, StringComparison.OrdinalIgnoreCase)
            ? new(kind, observation, model, actual, frames) : null;
    }
}
