using System.Security.Cryptography;
using System.Text;
using Broker.Services;

namespace Integration.Tests.Fixtures;

// For transport tests with synthetic files only. Never registered by Broker.
internal sealed class FixtureReleaseGate : ISemanticReleaseGate
{
    public async Task<ReleaseDecision> CheckAsync(ReleaseCandidate candidate, CancellationToken ct)
    {
        var bytes = candidate.FilePath != null
            ? await File.ReadAllBytesAsync(candidate.FilePath, ct) : Encoding.UTF8.GetBytes(candidate.Text ?? "");
        var sha = Convert.ToHexString(SHA256.HashData(bytes));
        var valid = bytes.Length != 0 && !string.IsNullOrWhiteSpace(candidate.Requirement)
            && (candidate.ExpectedSha256 is null || sha.Equals(candidate.ExpectedSha256, StringComparison.OrdinalIgnoreCase));
        return new(valid, "fixture_transport", sha);
    }
}
