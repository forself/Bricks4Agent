using System.Text.Json;
using BrokerCore.Models;
using BrokerCore.Services;

namespace Broker.Services.Atomic;

public interface IAtomicVerificationClient
{
    Task<AtomicVerificationClientResponse> VerifyAsync(
        AtomicTaskChainVerificationPrompt prompt,
        CancellationToken cancellationToken = default);
}

public sealed record AtomicVerificationClientResponse(string ModelName, string RawResponse);

public sealed record AtomicTaskChainVerificationPrompt(
    AtomicVerificationPhase Phase,
    string ChainId,
    string Proposition,
    string Purpose,
    string Evidence);

public sealed class AtomicTaskChainVerificationRequest
{
    public string ChainId { get; init; } = string.Empty;
    public string Proposition { get; init; } = string.Empty;
    public string Purpose { get; init; } = string.Empty;
    public string Evidence { get; init; } = string.Empty;
}

public sealed class AtomicTaskChainVerificationResult
{
    private AtomicTaskChainVerificationResult(
        AtomicVerificationPhase phase,
        AtomicVerificationDecision decision,
        double? score,
        string modelName,
        string evidenceDigest,
        string rawResponseOrReason)
    {
        Phase = phase;
        Decision = decision;
        Score = score;
        ModelName = modelName;
        EvidenceDigest = evidenceDigest;
        RawResponseOrReason = rawResponseOrReason;
    }

    public AtomicVerificationPhase Phase { get; }
    public AtomicVerificationDecision Decision { get; }
    public double? Score { get; }
    public string ModelName { get; }
    public string EvidenceDigest { get; }
    public string RawResponseOrReason { get; }

    public static AtomicTaskChainVerificationResult Allowed(
        AtomicVerificationPhase phase,
        string modelName,
        string evidenceDigest,
        string reason,
        double? score) =>
        new(phase, AtomicVerificationDecision.Allow, score, modelName, evidenceDigest, reason);

    public static AtomicTaskChainVerificationResult Denied(
        AtomicVerificationPhase phase,
        string modelName,
        string evidenceDigest,
        string reason,
        double? score = null) =>
        new(phase, AtomicVerificationDecision.Deny, score, modelName, evidenceDigest, reason);

    public AtomicVerificationRecord ToRecord(string chainId) => new()
    {
        ChainId = chainId,
        Phase = Phase,
        Decision = Decision,
        Score = Score,
        ModelName = ModelName,
        EvidenceDigest = EvidenceDigest,
        RawResponseOrReason = RawResponseOrReason
    };
}

public sealed class AtomicTaskChainVerifier
{
    private readonly IAtomicVerificationClient _client;

    public AtomicTaskChainVerifier(IAtomicVerificationClient client)
    {
        _client = client;
    }

    public Task<AtomicTaskChainVerificationResult> VerifyPreDispatchAsync(
        AtomicTaskChainVerificationRequest request,
        CancellationToken cancellationToken = default) =>
        VerifyAsync(AtomicVerificationPhase.Pre, request, cancellationToken);

    public Task<AtomicTaskChainVerificationResult> VerifyPostCompletionAsync(
        AtomicTaskChainVerificationRequest request,
        CancellationToken cancellationToken = default) =>
        VerifyAsync(AtomicVerificationPhase.Post, request, cancellationToken);

    private async Task<AtomicTaskChainVerificationResult> VerifyAsync(
        AtomicVerificationPhase phase,
        AtomicTaskChainVerificationRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (phase == AtomicVerificationPhase.Pre && string.IsNullOrWhiteSpace(request.Purpose))
        {
            return AtomicTaskChainVerificationResult.Denied(
                phase,
                string.Empty,
                string.Empty,
                "Missing purpose.");
        }

        var response = await _client.VerifyAsync(
            new AtomicTaskChainVerificationPrompt(
                phase,
                request.ChainId,
                request.Proposition,
                request.Purpose,
                request.Evidence),
            cancellationToken);

        return ParseResponse(phase, response);
    }

    private static AtomicTaskChainVerificationResult ParseResponse(
        AtomicVerificationPhase phase,
        AtomicVerificationClientResponse response)
    {
        using var document = TryParse(response.RawResponse, out var parseError);
        if (document is null)
        {
            return AtomicTaskChainVerificationResult.Denied(
                phase,
                response.ModelName,
                string.Empty,
                $"Invalid verifier JSON: {parseError}");
        }

        var root = document.RootElement;
        var decisionText = GetString(root, "decision");
        var score = GetNullableDouble(root, "score");
        var evidenceDigest = GetString(root, "evidence_digest") ?? string.Empty;
        var reason = GetString(root, "reason") ?? response.RawResponse;

        if (!string.Equals(decisionText, "allow", StringComparison.OrdinalIgnoreCase))
        {
            return AtomicTaskChainVerificationResult.Denied(
                phase,
                response.ModelName,
                evidenceDigest,
                reason,
                score);
        }

        var denialReason = GetDenialReason(phase, root);
        if (denialReason is not null)
        {
            return AtomicTaskChainVerificationResult.Denied(
                phase,
                response.ModelName,
                evidenceDigest,
                denialReason,
                score);
        }

        return AtomicTaskChainVerificationResult.Allowed(
            phase,
            response.ModelName,
            evidenceDigest,
            reason,
            score);
    }

    private static JsonDocument? TryParse(string rawResponse, out string parseError)
    {
        try
        {
            parseError = string.Empty;
            var document = JsonDocument.Parse(rawResponse, new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (document.RootElement.ValueKind == JsonValueKind.Object) return document;
            document.Dispose();
            parseError = "Object required.";
            return null;
        }
        catch (JsonException ex)
        {
            parseError = ex.Message;
            return null;
        }
    }

    private static string? GetDenialReason(AtomicVerificationPhase phase, JsonElement root)
    {
        if (string.IsNullOrWhiteSpace(GetString(root, "evidence_digest")))
            return "Missing evidence digest.";
        if (phase == AtomicVerificationPhase.Pre)
        {
            if (GetBoolean(root, "overreach"))
                return "Verifier denied overreach.";
            if (GetBoolean(root, "missing_purpose"))
                return "Verifier denied missing purpose.";
        }

        if (phase == AtomicVerificationPhase.Post && HasUnsupportedClaims(root))
            return $"Unsupported final response claims: {FormatUnsupportedClaims(root)}";

        return null;
    }

    private static bool HasUnsupportedClaims(JsonElement root)
    {
        if (!root.TryGetProperty("unsupported_claims", out var claims))
            return false;

        return claims.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.Array => claims.GetArrayLength() > 0,
            JsonValueKind.String => !string.IsNullOrWhiteSpace(claims.GetString()),
            _ => false
        };
    }

    private static string FormatUnsupportedClaims(JsonElement root)
    {
        var claims = root.GetProperty("unsupported_claims");
        if (claims.ValueKind != JsonValueKind.Array)
            return claims.ToString();

        var values = claims.EnumerateArray()
            .Select(claim => claim.ValueKind == JsonValueKind.String ? claim.GetString() : claim.ToString())
            .Where(claim => !string.IsNullOrWhiteSpace(claim));
        return string.Join(", ", values);
    }

    private static string? GetString(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var property))
            return null;
        return property.ValueKind == JsonValueKind.String ? property.GetString() : property.ToString();
    }

    private static double? GetNullableDouble(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var property))
            return null;
        return property.ValueKind == JsonValueKind.Number && property.TryGetDouble(out var value)
            ? value
            : null;
    }

    private static bool GetBoolean(JsonElement root, string propertyName) =>
        root.TryGetProperty(propertyName, out var property) &&
        property.ValueKind == JsonValueKind.True;
}
