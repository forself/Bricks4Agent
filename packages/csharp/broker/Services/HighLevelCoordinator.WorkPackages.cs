namespace Broker.Services;

public partial class HighLevelCoordinator
{
    private readonly PendingWorkPackages _workPackages = new(TimeProvider.System);

    private static HighLevelProcessResult PackageError(PackageOwner owner, string code) => new()
    {
        EffectiveUserId = owner.User,
        Error = code,
        DecisionReason = "request package rejected",
        Reply = code switch
        {
            "production_disabled" => ProductionPermissionDeniedReply,
            "transport_disabled" => "目前你的帳戶不能使用交通查詢。",
            "query_disabled" => "目前你的帳戶不能使用受控查詢。",
            "media_unavailable" => "請在已綁定的 LINE 私訊使用已啟用的媒體服務。",
            "review_boundary" => "未派工：需另外核准的草稿或媒體提案只能放在最後一步。請拆成不同工作包。",
            "invalid_work_package" => "未派工：請檢查分組、欄位和長度，再重新提出請求。",
            "work_package_busy" => "未派工：待確認工作包已滿，請稍後重試。",
            "no_pending_draft" => "目前沒有待確認的草稿。工作包請使用對應的確認按鈕。",
            _ => "未派工：工作包已失效或不屬於你，請重新提出請求。"
        }
    };

    private string? CheckStep(PackageOwner owner, HighLevelUserProfile profile, RequestStep step)
    {
        if (ResolveRegistrationStatus(profile) is HighLevelRegistrationStatus.Rejected or HighLevelRegistrationStatus.DeniedByPolicy)
            return "registration_not_allowed";
        var permissions = GetEffectivePermissions(profile);
        return step.Kind switch
        {
            "question" => null,
            "search" or "query" => permissions.AllowQuery ? null : "query_disabled",
            "rail" or "hsr" or "bus" or "flight" => permissions.AllowTransport ? null : "transport_disabled",
            "image" or "video" or "landmark" or "subject" or "scene" or "action" =>
                !owner.Portal && LineUserIdPattern.IsMatch(owner.Sender) && _mediaJobs?.Allowed(owner.User, owner.Sender) == true
                ? null : "media_unavailable",
            "site_rebuild" or "system_scaffold" or "code_modify" or "doc_gen" or "code_gen" or "task_management" =>
                permissions.AllowProduction ? null : "production_disabled",
            _ => "invalid_work_package"
        };
    }

    private HighLevelProcessResult OfferPackage(PackageOwner owner, HighLevelUserProfile profile,
        Func<RequestWorkPackage> build)
    {
        RequestWorkPackage package;
        try { package = build(); }
        catch (RequestWorkPackage.ReviewBoundaryException) { return PackageError(owner, "review_boundary"); }
        catch (FormatException) { return PackageError(owner, "invalid_work_package"); }

        // Never let display redaction hide part of what would actually be executed.
        if (RedactHostPaths(package.Preview) != package.Preview)
            return PackageError(owner, "invalid_work_package");
        foreach (var step in package.Leaves)
            if (CheckStep(owner, profile, step) is { } denial) return PackageError(owner, denial);
        var token = _workPackages.Offer(owner, package);
        if (token == null) return PackageError(owner, "work_package_busy");
        return new()
        {
            EffectiveUserId = owner.User, Reply = package.Preview, WorkPackageToken = token,
            DecisionReason = "work package awaiting explicit confirmation"
        };
    }

    private async Task<HighLevelProcessResult> RespondToPackageAsync(PackageOwner owner, string control,
        HighLevelUserProfile profile, HighLevelTaskDraft? draft, long? eventMs, CancellationToken ct)
    {
        // A receipt carries no editable plan or slots. Consume before the first await.
        if (control.Split(' ') is not ["/工作包", { Length: 32 } token, "confirm" or "cancel"] ||
            _workPackages.Take(owner, token) is not { } package)
            return PackageError(owner, "stale_work_package");
        if (control.EndsWith(" cancel", StringComparison.Ordinal))
            return new() { EffectiveUserId = owner.User, Reply = "已取消工作包，未派工。", DecisionReason = "work package cancelled" };

        var steps = package.Leaves.ToArray();
        foreach (var step in steps)
            if (CheckStep(owner, profile, step) is { } denial) return PackageError(owner, denial);
        if (draft != null || (await _projectInterviewStateService.LoadTaskDocumentAsync("line", owner.User, ct)).IsActiveSession)
            return PackageError(owner, "stale_work_package");

        var messages = new List<string>();
        HighLevelProcessResult result = null!;
        foreach (var step in steps)
        {
            ct.ThrowIfCancellationRequested();
            var current = LoadUserProfile("line", owner.User);
            var blocked = current == null || ResolvePendingDraft("line", owner.User, current) != null ||
                !owner.Portal && LineUserIdPattern.IsMatch(owner.Sender) && _lineVerification != null &&
                _lineVerification.ResolvePortalUserIdForLineUser(owner.Sender) != owner.User;
            var error = blocked ? "stale_work_package" : CheckStep(owner, current!, step);
            result = error == null
                ? await RunStepAsync(owner, current!, step, eventMs, ct)
                : PackageError(owner, error);
            if (steps.Length == 1) return result;
            var state = result.Error != null ? "停止" : step.NeedsReview ? "待核對" : "已處理";
            messages.Add($"步驟 {step.Path}｜{state}\n{result.Reply}");
            if (result.FollowUpMessages != null) messages.AddRange(result.FollowUpMessages);
            if (result.Error != null) break;
        }

        var pages = new List<string>();
        foreach (var message in messages)
        {
            if (pages.Count == 0 || pages[^1].Length + message.Length > 4898) pages.Add(message);
            else pages[^1] += "\n\n" + message;
        }
        result.Reply = pages[0];
        result.FollowUpMessages = pages.Skip(1).ToList();
        return result;
    }

    private async Task<HighLevelProcessResult> RunStepAsync(PackageOwner owner, HighLevelUserProfile profile,
        RequestStep step, long? eventMs, CancellationToken ct)
    {
        if (step.Kind is "image" or "video" or "landmark" or "subject" or "scene" or "action")
        {
            var reply = step.Revision != null
                ? await _mediaJobs!.RespondToFieldAsync(owner.User, owner.Sender, step.Revision, step.Kind, step.Value, eventMs)
                : await _mediaJobs!.StartAsync(owner.User, owner.Sender, new(step.Kind, step.Value, step.Seconds));
            return new() { EffectiveUserId = owner.User, Mode = HighLevelRouteMode.Production, Reply = reply,
                DecisionReason = "confirmed media proposal request" };
        }

        // Construct a typed input; a slot beginning with /, ?, # or confirm is still
        // data. Neither an answer nor the displayed template is parsed as a command.
        var kind = step.Kind switch
        {
            "question" => HighLevelInputKind.Conversation,
            "query" or "search" or "rail" or "bus" or "hsr" or "flight" => HighLevelInputKind.Query,
            "site_rebuild" or "system_scaffold" or "code_modify" or "doc_gen" or "code_gen" or "task_management" =>
                HighLevelInputKind.Production,
            _ => throw new InvalidOperationException("Unknown approved request type.")
        };
        var parsed = new HighLevelParsedInput
        {
            Kind = kind, Raw = step.Value, Trimmed = step.Value, Body = step.Value, Normalized = step.Value.ToLowerInvariant(),
            QueryCommand = kind == HighLevelInputKind.Query && step.Kind != "query" ? step.Kind : "",
            QueryArgument = kind == HighLevelInputKind.Query ? step.Value : "",
            ProductionArgument = kind == HighLevelInputKind.Production ? step.Value : ""
        };
        var decision = new HighLevelRouteDecision
        {
            Mode = kind switch
            {
                HighLevelInputKind.Production => HighLevelRouteMode.Production,
                HighLevelInputKind.Query => HighLevelRouteMode.Query,
                _ => HighLevelRouteMode.Conversation
            },
            TaskType = kind == HighLevelInputKind.Production ? step.Kind : kind == HighLevelInputKind.Query ? "query" : "analysis",
            Reason = kind == HighLevelInputKind.Conversation ? "default conversation route" : "confirmed work package"
        };
        return await ExecuteApprovedStepAsync(owner.User, profile, parsed, decision, ct);
    }
}
