using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BrokerCore.Services;

namespace Broker.Services;

public sealed record ReleaseCandidate(string TaskId, string Kind, string Requirement, string FileName,
    string? FilePath = null, string? Text = null, string? ExpectedSha256 = null, string? Measurements = null,
    int? RequestedSeconds = null, MediaProposal? Proposal = null, MediaReview? Review = null);

public sealed record SemanticNode(string Kind, string Value, IReadOnlyList<SemanticNode>? Children = null);
public sealed record ReleaseDecision(bool Allowed, string Code, string Sha256);

public interface ISemanticReleaseGate
{
    Task<ReleaseDecision> CheckAsync(ReleaseCandidate candidate, CancellationToken cancellationToken);
}

// Two independent inputs and an exclusive switch. No model or worker-provided verdict.
public sealed class SemanticReleaseGate(IAuditService audit, ILogger<SemanticReleaseGate> logger,
    IConfiguration? config = null) : ISemanticReleaseGate
{
    public const string WorkflowVersion = "release-v2";
    internal sealed record Difference(string Port, string Path, string? Expected, string? Observed);

    public async Task<ReleaseDecision> CheckAsync(ReleaseCandidate candidate, CancellationToken cancellationToken)
    {
        string digest = "", code;
        var trace = new List<string>();
        IReadOnlyList<Difference> differences = [];
        var media = candidate.Kind is "image" or "video";
        MediaSimilarity.Field[] fields = [];
        int? threshold = null;
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            trace.Add("request");
            if (string.IsNullOrWhiteSpace(candidate.TaskId)) throw new InvalidDataException();
            var expected = ReleaseRequirements.Compile(candidate.Kind, candidate.Requirement, candidate.RequestedSeconds);
            trace.Add("artifact");
            if (media && (candidate.Proposal?.ValidFor(candidate.Kind) != true ||
                candidate.Proposal.Prompt != candidate.Requirement)) code = "proposal_required";
            else if (media && candidate.Review?.Kind != candidate.Kind) code = "review_required";
            else
            {
                var evidence = await ReleaseEvidenceReader.ReadAsync(candidate, cancellationToken);
                digest = evidence.Sha256;
                trace.Add("compare");
                differences = Compare(expected, evidence.Nodes);
                code = Route(differences);
                if (media && code == "matched")
                {
                    trace.Add("similarity");
                    threshold = config?.GetValue("LineMedia:MinimumSimilarityPercent", 80) ?? 80;
                    fields = MediaSimilarity.Compare(candidate.Proposal!, candidate.Review!.Observation);
                    if (threshold is < 1 or > 100) code = "invalid_threshold";
                    else if (fields.Any(f => f.Required == 0)) code = "contract_required";
                    else if (fields.Any(f => f.Conflict)) code = "content_conflict";
                    else if (fields.Any(f => f.Percent < threshold)) code = "similarity_below_threshold";
                }
            }
            trace.Add("switch");
            if (code == "matched" && candidate.FilePath != null)
            {
                await using var file = File.OpenRead(candidate.FilePath);
                var actual = Convert.ToHexString(await SHA256.HashDataAsync(file, cancellationToken));
                if (!actual.Equals(digest, StringComparison.OrdinalIgnoreCase)) code = "artifact_changed";
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception e)
        {
            logger.LogWarning("Publication stopped at {Node}: {Type}", trace.LastOrDefault(), e.GetType().Name);
            code = "insufficient_evidence";
        }

        cancellationToken.ThrowIfCancellationRequested();
        trace.Add(code == "matched" ? "release" : "stop");
        try
        {
            // Private values and paths stay out of the audit trail. Hashes allow repeatable comparison.
            var report = new
            {
                workflow = WorkflowVersion, trace, code, artifactSha256 = digest,
                requestSha256 = Hash(candidate.Requirement), kind = candidate.Kind,
                media = !media ? null : new
                {
                    rules = MediaSimilarity.Version, threshold, fields, candidate.RequestedSeconds,
                    proposalSha256 = Hash(JsonSerializer.Serialize(candidate.Proposal)),
                    descriptionSha256 = Hash(candidate.Review?.Description), reviewerSha256 = Hash(candidate.Review?.Model),
                    sourceSha256 = candidate.Review?.SourceSha256, frameCount = candidate.Review?.FrameCount
                },
                counts = differences.GroupBy(d => d.Port).ToDictionary(group => group.Key, group => group.Count()),
                issues = differences.Where(d => d.Port != "same").Take(32).Select(d =>
                    new { d.Port, key = Hash(d.Path), expected = Hash(d.Expected), observed = Hash(d.Observed) })
            };
            audit.RecordEvent(candidate.TaskId, "SEMANTIC_RELEASE_CHECK", taskId: candidate.TaskId,
                details: JsonSerializer.Serialize(report, JsonSerializerOptions.Web));
        }
        catch (Exception)
        {
            logger.LogError("Could not record release decision. Publication stopped.");
            code = "audit_unavailable";
        }
        return new(code == "matched", code, digest);
    }

    private static string? Hash(string? value) => value == null ? null :
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static string Route(IReadOnlyList<Difference> diff)
    {
        if (diff.Count == 0 || diff.Any(d => d.Port == "unresolved")) return "contract_required";
        if (diff.Any(d => d.Port == "only_request")) return "missing_requirement";
        if (diff.Any(d => d.Port == "different")) return "value_mismatch";
        if (diff.Any(d => d.Port == "only_artifact")) return "unexpected_capability";
        return diff.All(d => d.Port == "same") ? "matched" : "unknown_output";
    }

    internal static IReadOnlyList<Difference> Compare(IReadOnlyList<SemanticNode> requested,
        IReadOnlyList<SemanticNode> observed)
    {
        var left = Index(requested);
        var right = Index(observed);
        var output = new List<Difference>();
        foreach (var path in left.Keys.Union(right.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var hasExpected = left.TryGetValue(path, out var expected);
            var hasObserved = right.TryGetValue(path, out var actual);
            var key = path[(path.LastIndexOf('/') + 1)..];
            if (key == "unresolved") output.Add(new("unresolved", path, expected, actual));
            // These are descriptive details, not additional capabilities.
            else if (!hasExpected && key is "label" or "assemblies" or "levels" or "walls" or "objects" or "resolution")
                continue;
            else output.Add(new(!hasExpected ? "only_artifact" : !hasObserved ? "only_request" :
                expected == actual ? "same" : "different", path, expected, actual));
        }
        return output;
    }

    // A field is identified by its full ancestry, not by a token found anywhere in the package.
    private static Dictionary<string, string> Index(IReadOnlyList<SemanticNode> nodes)
    {
        var index = new Dictionary<string, string>(StringComparer.Ordinal);
        void Walk(IReadOnlyList<SemanticNode> siblings, string parent, int depth)
        {
            if (depth > 8) throw new InvalidDataException();
            var ordinal = 0;
            foreach (var node in siblings)
            {
                if (index.Count >= 8192 || string.IsNullOrWhiteSpace(node.Value)) throw new InvalidDataException();
                var value = node.Value.Normalize(NormalizationForm.FormC);
                var key = node.Kind switch
                {
                    "page" or "field" or "action" or "component" => node.Kind + ":" + Uri.EscapeDataString(value),
                    "line" or "element" => node.Kind + ":" + ordinal++,
                    _ => node.Kind
                };
                var path = parent + "/" + key;
                if (!index.TryAdd(path, value)) throw new InvalidDataException("Duplicate semantic key.");
                if (node.Children != null) Walk(node.Children, path, depth + 1);
            }
        }
        Walk(nodes, "", 0);
        return index;
    }
}
