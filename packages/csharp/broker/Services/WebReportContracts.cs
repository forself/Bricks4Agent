namespace Broker.Services;

// Keep the original URL (including path case and query) when displaying a citation.
internal static class CitationUrl
{
    public static bool Valid(string? value) =>
        value is { Length: > 0 and <= 1500 } &&
        !value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) ||
            char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) &&
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" &&
        uri.UserInfo.Length == 0 && uri.IsWellFormedOriginalString();
}

/// <summary>A single web source gathered for a report: search metadata plus optionally fetched body text.</summary>
public sealed record WebReportSource(string Title, string Url, string Snippet, string Content = "");

/// <summary>The synthesized report plus the sources it cites.</summary>
public sealed class WebReportResult
{
    public string Topic { get; init; } = string.Empty;
    public string Markdown { get; init; } = string.Empty;
    public IReadOnlyList<WebReportSource> Sources { get; init; } = [];

    /// <summary>True only if a closed model response supplied at least one verified, cited extract.</summary>
    public bool LlmSucceeded { get; init; }

    public string FileName { get; init; } = string.Empty;
}

/// <summary>Seam over web search + fetch so the synthesis pipeline can be unit-tested without network access.</summary>
public interface IWebContentProvider
{
    Task<IReadOnlyList<WebReportSource>> SearchAsync(string topic, int maxSources, CancellationToken ct);

    Task<string> FetchAsync(string url, int maxLength, CancellationToken ct);
}

/// <summary>Requests JSON slots only. The composer validates all fields before rendering.</summary>
public interface IWebReportLlm
{
    Task<string?> SynthesizeAsync(string prompt, CancellationToken ct);
}
