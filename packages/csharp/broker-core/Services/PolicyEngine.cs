using System.Text.Json;
using BrokerCore.Contracts;
using BrokerCore.Models;

namespace BrokerCore.Services;

/// <summary>
/// Broker 政策裁決引擎。
///
/// 核心原則：
/// 1. capability 決定「功能層」：這次請求在做什麼。
/// 2. scope 決定「範圍層」：這個 capability 可作用在哪些 route / path。
/// 3. payload 統一採用 { route, args, project_root }，schema 只驗證 args。
/// </summary>
public class PolicyEngine : IPolicyEngine
{
    private readonly ISchemaValidator _schemaValidator;
    private readonly PolicyEngineOptions _options;

    public PolicyEngine(ISchemaValidator schemaValidator, PolicyEngineOptions? options = null)
    {
        _schemaValidator = schemaValidator;
        _options = options ?? new PolicyEngineOptions();
    }

    /// <inheritdoc />
    public PolicyResult Evaluate(
        ExecutionRequest request,
        Capability capability,
        CapabilityGrant grant,
        BrokerTask task,
        int currentEpoch,
        int tokenEpoch)
    {
        if (tokenEpoch < currentEpoch)
        {
            return PolicyResult.Deny(
                $"Token epoch ({tokenEpoch}) is behind system epoch ({currentEpoch}). Token invalidated by kill switch.");
        }

        // ── 路由必須相符（硬檢查） ──
        var requestedRoute = ExtractRoute(request.RequestPayload) ?? capability.Route;
        if (!string.IsNullOrWhiteSpace(requestedRoute) &&
            !requestedRoute.Equals(capability.Route, StringComparison.OrdinalIgnoreCase))
        {
            return PolicyResult.Deny(
                $"Payload route '{requestedRoute}' does not match capability route '{capability.Route}'.");
        }

        // ── 硬安全檢查（一律 Deny） ──
        if (ViolatesConfirmedPayload(grant.ScopeOverride, request.RequestPayload))
            return PolicyResult.Deny("Request does not match the confirmed work package.");

        if (!IsPathSandboxed(request.RequestPayload))
        {
            return PolicyResult.Deny("File path violates sandbox restrictions.");
        }

        if (ContainsBlacklistedCommand(request.RequestPayload))
        {
            return PolicyResult.Deny("Request contains blacklisted command.");
        }

        var argsPayload = ExtractArgsPayload(request.RequestPayload);
        var (isValid, errorMsg) = _schemaValidator.Validate(argsPayload, capability.ParamSchema);
        if (!isValid)
        {
            return PolicyResult.Deny($"Payload schema validation failed: {errorMsg}");
        }

        // ── §18.2 風險/審批裁決 ──
        // 對照 docs/designs/RiskClassificationAndApproval-2026-06-13.md:
        //   deny → Deny;High/Critical → RequireApproval;
        //   auto_if_task_scope_match → scope 內 Allow、逸出 RequireApproval;
        //   auto → scope 內 Allow、逸出 Deny(硬邊界,如使用者私有資料夾)。
        var inScope = IsScopeValid(request.RequestPayload, requestedRoute, grant.ScopeOverride, task.ScopeDescriptor);
        var policy = (capability.ApprovalPolicy ?? "auto").Trim().ToLowerInvariant();

        if (policy == "deny")
        {
            return PolicyResult.Deny($"Capability '{capability.CapabilityId}' is policy-denied.");
        }

        // High/Critical 本質跨使用者 → 管理員層審批
        if (capability.RiskLevel >= RiskLevel.High)
        {
            return PolicyResult.RequireApproval(
                $"Capability '{capability.CapabilityId}' is risk level {capability.RiskLevel}; approval required.",
                ApproverTier.Admin,
                capability.RiskLevel == RiskLevel.Critical ? 2 : 1);
        }

        switch (policy)
        {
            // 使用者權限內、但需確認 → 使用者本人在自己介面批
            case "require_approval":
                return PolicyResult.RequireApproval(
                    $"Capability '{capability.CapabilityId}' requires approval.",
                    ApproverTier.User);

            case "require_dual_approval":
                return PolicyResult.RequireApproval(
                    $"Capability '{capability.CapabilityId}' requires dual approval.",
                    ApproverTier.Admin,
                    requiredApprovalCount: 2);

            case "auto_if_task_scope_match":
                // scope 內 auto;逸出使用者 scope = 超出其權限 → 管理員層
                return inScope
                    ? PolicyResult.Allow()
                    : PolicyResult.RequireApproval(
                        "Request is outside the granted scope; approval required.",
                        ApproverTier.Admin);

            case "auto":
            default:
                return inScope
                    ? PolicyResult.Allow()
                    : PolicyResult.Deny("Request resource is outside the granted scope.");
        }
    }

    // Only the issuing Broker can freeze a complete payload in a grant. Unlike
    // ordinary out-of-scope requests, edits cannot be escalated to an approver.
    private static bool ViolatesConfirmedPayload(string? scope, string payload)
    {
        if (string.IsNullOrWhiteSpace(scope)) return false;
        var strict = new JsonDocumentOptions { AllowDuplicateProperties = false };
        try
        {
            using var grant = JsonDocument.Parse(scope, strict);
            if (grant.RootElement.ValueKind != JsonValueKind.Object ||
                !grant.RootElement.TryGetProperty("confirmed_payload", out var frozen)) return false;
            if (frozen.ValueKind != JsonValueKind.Object ||
                !frozen.TryGetProperty("route", out var route) || route.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(route.GetString()) ||
                !frozen.TryGetProperty("args", out var args) || args.ValueKind != JsonValueKind.Object)
                return true;
            using var actual = JsonDocument.Parse(payload, strict);
            return !JsonElement.DeepEquals(frozen, actual.RootElement);
        }
        catch (JsonException)
        {
            // A broken legacy scope already fails IsScopeValid (deny or admin review).
            // Duplicate fields in parseable grants and invalid pinned requests are hard failures.
            return IsScopeJsonValid(scope);
        }
    }

    /// <summary>
    /// 請求是否在 grant（或 task）的 scope 之內。
    /// fail-closed：scope 的 routes／paths 格式不正確，或判斷過程中發生任何例外，都視為不在 scope 內，
    /// 由呼叫端依審批政策改為 Deny 或送審，絕不因例外而放行。
    /// </summary>
    internal static bool IsScopeValid(string payload, string requestedRoute, string grantScope, string taskScope)
    {
        if (!IsScopeJsonValid(grantScope) || !IsScopeJsonValid(taskScope))
            return false;

        try
        {
            var scopeRoutes = ExtractRoutes(grantScope) ?? ExtractRoutes(taskScope);
            if (scopeRoutes is { Count: > 0 })
            {
                if (string.IsNullOrWhiteSpace(requestedRoute))
                    return false;

                if (!scopeRoutes.Contains(requestedRoute, StringComparer.OrdinalIgnoreCase))
                    return false;
            }

            var scopePaths = ExtractScopePaths(grantScope) ?? ExtractScopePaths(taskScope);
            if (scopePaths is not { Count: > 0 })
                return true;

            var projectRoot = ExtractProjectRoot(payload);
            var requestedPaths = ExtractRequestedPaths(payload, projectRoot);
            if (requestedPaths.Count == 0)
                return true;

            var normalizedAllowed = scopePaths
                .Select(path => NormalizePath(ResolvePath(path, projectRoot) ?? path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            return requestedPaths.All(requestPath =>
                normalizedAllowed.Any(allowedPath => IsPathWithin(requestPath, allowedPath)));
        }
        catch
        {
            // fail-closed：無法判斷就不在 scope 內。
            return false;
        }
    }

    private static bool IsScopeJsonValid(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return true;

        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch
        {
            return false;
        }
    }

    private bool IsPathSandboxed(string payload)
    {
        try
        {
            var projectRoot = ExtractProjectRoot(payload);
            var rawPaths = ExtractRawRequestedPaths(payload);

            foreach (var rawPath in rawPaths)
            {
                var decoded = Uri.UnescapeDataString(rawPath);

                if (decoded.Contains("..", StringComparison.Ordinal) || rawPath.Contains("..", StringComparison.Ordinal))
                    return false;

                if (decoded.Contains('~') || rawPath.Contains('~'))
                    return false;

                if (decoded.Contains('\0') || rawPath.Contains('\0'))
                    return false;

                var normalized = NormalizePath(ResolvePath(decoded, projectRoot) ?? decoded);
                foreach (var prefix in _options.ForbiddenPathPrefixes)
                {
                    if (normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        if (normalized.Length == prefix.Length ||
                            normalized[prefix.Length] == '/')
                            return false;
                    }
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private bool ContainsBlacklistedCommand(string payload)
    {
        try
        {
            var command = ExtractCommand(payload);
            if (string.IsNullOrWhiteSpace(command))
                return false;

            command = command.Trim();

            foreach (var exact in _options.CommandExactBlacklist)
            {
                if (command.Equals(exact, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            foreach (var prefix in _options.CommandPrefixBlacklist)
            {
                if (command.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            foreach (var sql in _options.SqlBlacklist)
            {
                if (command.Contains(sql, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    private static string ExtractArgsPayload(string payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Object)
                return args.GetRawText();
            if (doc.RootElement.TryGetProperty("tool_args", out var legacyArgs) && legacyArgs.ValueKind == JsonValueKind.Object)
                return legacyArgs.GetRawText();
        }
        catch
        {
            // fall through
        }

        return payload;
    }

    private static string? ExtractRoute(string payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            return TryGetString(doc.RootElement, "route", "tool_name");
        }
        catch
        {
            return null;
        }
    }

    private static string? ExtractProjectRoot(string payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            return TryGetString(doc.RootElement, "project_root");
        }
        catch
        {
            return null;
        }
    }

    private static string? ExtractCommand(string payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var args = GetArgsElement(doc.RootElement);
            return TryGetString(args, "command");
        }
        catch
        {
            return null;
        }
    }

    private static List<string> ExtractRequestedPaths(string payload, string? projectRoot)
    {
        return ExtractRawRequestedPaths(payload)
            .Select(path => NormalizePath(ResolvePath(path, projectRoot) ?? path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static readonly string[] PathKeys = { "path", "file_path", "directory", "cwd" };

    /// <summary>
    /// payload 中所有路徑鍵的值：args、tool_args（都要是物件）與根層三個位置的聯集。
    /// worker 依 args → tool_args → 根層的順序只取其中一個位置的參數；這裡全部檢查，
    /// 不論 worker 最後取用哪一個位置，它拿到的路徑都經過 sandbox 與 scope 檢查。
    /// </summary>
    internal static List<string> ExtractRawRequestedPaths(string payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            var results = new List<string>();
            if (root.ValueKind != JsonValueKind.Object)
                return results;

            if (root.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Object)
                AddIfPresent(results, args, PathKeys);
            if (root.TryGetProperty("tool_args", out var legacyArgs) && legacyArgs.ValueKind == JsonValueKind.Object)
                AddIfPresent(results, legacyArgs, PathKeys);
            AddIfPresent(results, root, PathKeys);

            return results
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }
        catch
        {
            return new List<string>();
        }
    }

    private static void AddIfPresent(List<string> results, JsonElement element, params string[] propertyNames)
    {
        foreach (var name in propertyNames)
        {
            if (element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
            {
                var text = value.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                    results.Add(text);
            }
        }
    }

    private static JsonElement GetArgsElement(JsonElement root)
    {
        if (root.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Object)
            return args;
        if (root.TryGetProperty("tool_args", out var legacyArgs) && legacyArgs.ValueKind == JsonValueKind.Object)
            return legacyArgs;
        return root;
    }

    private static List<string>? ExtractScopePaths(string json)
        => ExtractScopeStringList(json, "paths");

    private static List<string>? ExtractRoutes(string json)
        => ExtractScopeStringList(json, "routes");

    /// <summary>
    /// scope 中某個字串陣列鍵的值。scope 為空或沒有這個鍵時回傳 null（不限制）。
    /// 鍵存在但不是字串陣列（例如字串、物件，或陣列中有非字串元素）時丟出 <see cref="FormatException"/>：
    /// 格式錯誤的限制不能被當成「沒有限制」，由 <see cref="IsScopeValid"/> 的 catch 視為不在 scope 內。
    /// </summary>
    private static List<string>? ExtractScopeStringList(string json, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty(propertyName, out var values) ||
            values.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (values.ValueKind != JsonValueKind.Array)
            throw new FormatException($"Scope '{propertyName}' must be an array of strings.");

        var result = new List<string>();
        foreach (var value in values.EnumerateArray())
        {
            if (value.ValueKind != JsonValueKind.String)
                throw new FormatException($"Scope '{propertyName}' must be an array of strings.");

            var text = value.GetString();
            if (!string.IsNullOrWhiteSpace(text))
                result.Add(text);
        }

        return result;
    }

    private static string? ResolvePath(string path, string? projectRoot)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;

            var decoded = Uri.UnescapeDataString(path);

            if (!string.IsNullOrWhiteSpace(projectRoot) && !Path.IsPathRooted(decoded))
                return Path.GetFullPath(Path.Combine(projectRoot, decoded));

            return Path.GetFullPath(decoded);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsPathWithin(string path, string allowedPath)
    {
        if (path.Equals(allowedPath, StringComparison.OrdinalIgnoreCase))
            return true;

        return path.StartsWith(allowedPath + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizePath(string path)
    {
        return path.Replace('\\', '/').TrimEnd('/');
    }

    private static string? TryGetString(JsonElement element, params string[] propertyNames)
    {
        foreach (var name in propertyNames)
        {
            if (element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                return value.GetString();
        }

        return null;
    }
}
