using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using BrokerCore.Contracts;
using BrokerCore.Models;

namespace Broker.Services;

public sealed record MediaProposal(string Subject, string Scene, string? Action)
{
    public string Prompt => Action == null ? $"{Subject}，{Scene}" : $"{Subject}，{Scene}，{Action}";

    internal static bool ValidText(string? value, int limit = 100) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= limit && value == value.Trim() &&
        !value.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) is
            System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator
            or System.Globalization.UnicodeCategory.ParagraphSeparator) && value.Any(char.IsLetterOrDigit);

    internal bool ValidFor(string kind) => FixedReply.ValidSlot(Subject) && FixedReply.ValidSlot(Scene) &&
        (kind == "image" && Action == null || kind == "video" && FixedReply.ValidSlot(Action));
}

public sealed partial class LineMediaJobs
{
    // One immutable revision per user. No GPU reservation, worker session or generation
    // grant is kept while waiting for a reply. A change always rotates the card token.
    private sealed record Draft(string Recipient, LineMediaCommand Brief, string? Subject = null,
        string? Scene = null, string? Action = null, string? Question = null, MediaProposal? Ready = null,
        string Token = "", DateTime Expires = default);
    private readonly ConcurrentDictionary<string, Draft> proposals = new();
    private const string Stale = "這張提案卡已失效或不屬於你。請使用最新的卡片，或從常用請求重新開始。";
    private const string Busy = "你已有一筆媒體任務處理中。";

    private async Task<string> StartProposalAsync(string user, string recipient, LineMediaCommand brief)
    {
        if (!active.TryAdd(user, 0)) return Busy;
        try
        {
            foreach (var expired in proposals.Where(p => p.Value.Expires <= DateTime.UtcNow))
                proposals.TryRemove(expired);
            return await ProposeAsync(user, new Draft(recipient, brief));
        }
        finally { active.TryRemove(user, out _); }
    }

    public async Task<string> RespondAsync(string user, string recipient, string message, long? eventMs)
    {
        var parts = message.Split(' ', 4, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3 || parts[0] != "/媒體提案") return Stale;
        return await RespondToFieldAsync(user, recipient, parts[1], parts[2], parts.ElementAtOrDefault(3), eventMs);
    }

    internal async Task<string> RespondToFieldAsync(string user, string recipient, string revision,
        string field, string? value, long? eventMs)
    {
        if (!Allowed(user, recipient)) return Stale;
        if (!active.TryAdd(user, 0)) return Busy;
        var enqueued = false;
        try
        {
            if (!proposals.TryGetValue(user, out var draft) || draft.Token != revision ||
                draft.Recipient != recipient || draft.Expires <= DateTime.UtcNow) return Stale;
            if (value == null && field == "cancel")
            {
                proposals.TryRemove(user, out _);
                return "已取消提案，未派工。";
            }
            if (value == null && field == "confirm")
            {
                if (draft.Ready == null || draft.Question != null) return "請先補齊提案內容。";
                var command = draft.Brief with { Prompt = draft.Ready.Prompt };
                var confirmed = eventMs is > 0 ? eventMs.Value : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                enqueued = queue.Writer.TryWrite(new(user, recipient, command, null, false, draft.Ready, confirmed));
                if (!enqueued) return "媒體佇列已滿，請稍後再點確認派工。";
                proposals.TryRemove(user, out _);
                return "已確認這一版提案，生成任務已排隊。";
            }
            if (value == null || field is not ("subject" or "scene" or "action") ||
                field == "action" && draft.Brief.Kind != "video" ||
                draft.Question != null && draft.Question != field) return Stale;
            var answer = value.Trim();
            if (!MediaProposal.ValidText(answer)) return "請輸入 1 至 100 字的單行描述。";
            var updated = field switch
            {
                "subject" => draft with { Subject = answer },
                "scene" => draft with { Scene = answer },
                _ => draft with { Action = answer }
            };
            return await ProposeAsync(user, updated with { Ready = null, Question = null });
        }
        finally { if (!enqueued) active.TryRemove(user, out _); }
    }

    private async Task<string> ProposeAsync(string user, Draft draft)
    {
        const string capability = "media.propose", route = "media_propose";
        var principal = "line:" + user;
        var task = broker.CreateTask(principal, "media_proposal", "{}", principal, "role_executor");
        var session = sessions.RegisterSession(task.TaskId, principal, "role_executor",
            Guid.NewGuid().ToString("N"), epochs.GetCurrentEpoch(), "");
        try
        {
            var video = draft.Brief.Kind == "video";
            var args = new JsonObject { ["kind"] = draft.Brief.Kind, ["brief"] = draft.Brief.Prompt };
            if (video) args["seconds"] = draft.Brief.Seconds;
            if (draft.Subject != null) args["subject"] = draft.Subject;
            if (draft.Scene != null) args["scene"] = draft.Scene;
            if (draft.Action != null) args["action"] = draft.Action;
            caps.CreateGrant(task.TaskId, session.SessionId, principal, capability,
                JsonSerializer.Serialize(new { routes = new[] { route } }), 1, DateTime.UtcNow.AddMinutes(2));
            var request = await broker.SubmitExecutionRequestAsync(principal, task.TaskId, session.SessionId,
                capability, "LINE media proposal", JsonSerializer.Serialize(new { route, args }), "proposal", task.TaskId);
            if (request.ExecutionState != ExecutionState.Succeeded ||
                JsonNode.Parse(request.ResultPayload!, documentOptions: new JsonDocumentOptions
                    { AllowDuplicateProperties = false }) is not JsonObject result) throw new InvalidDataException();
            if (!Allowed(user, draft.Recipient)) return Stale;
            string title, type;
            var next = draft with { Token = Guid.NewGuid().ToString("N"), Expires = DateTime.UtcNow.AddMinutes(10) };
            if (result["state"]?.GetValue<string>() == "clarify")
            {
                var field = result["field"]?.GetValue<string>();
                var question = result["question"]?.GetValue<string>();
                if (result.Count != 3 || field is not ("subject" or "scene" or "action") || !video && field == "action" ||
                    question != MediaObservation.Question(field, draft.Brief.Prompt)) throw new InvalidDataException();
                next = next with { Question = field };
                type = "media_question_" + field;
                title = question!;
            }
            else if (result["state"]?.GetValue<string>() == "ready")
            {
                var p = new MediaProposal(result["subject"]?.GetValue<string>() ?? "",
                    result["scene"]?.GetValue<string>() ?? "", result["action"]?.GetValue<string>());
                if (result.Count != (video ? 4 : 3) || !p.ValidFor(draft.Brief.Kind) || draft.Subject != null && draft.Subject != p.Subject ||
                    draft.Scene != null && draft.Scene != p.Scene || draft.Action != null && draft.Action != p.Action)
                    throw new InvalidDataException();
                next = next with { Subject = p.Subject, Scene = p.Scene, Action = p.Action };
                var missing = !MediaSimilarity.HasEvidenceTerms(p.Subject) ? "subject" :
                    !MediaSimilarity.HasEvidenceTerms(p.Scene) ? "scene" :
                    p.Action != null && !MediaSimilarity.HasEvidenceTerms(p.Action) ? "action" : null;
                if (missing != null)
                {
                    next = next with { Question = missing };
                    type = "media_question_" + missing;
                    title = MediaObservation.Question(missing, draft.Brief.Prompt);
                }
                else
                {
                    next = next with { Ready = p };
                    type = "media_proposal_" + draft.Brief.Kind;
                    title = (video ? $"短片提案\n片長：{draft.Brief.Seconds} 秒" : "圖片提案\n片長：不適用") +
                        "\n" + new MediaObservation(p.Subject, p.Scene, p.Action ?? "不適用").Description +
                        "\n確認後依此版生成與驗收。「療癒」等感受詞僅供生成參考。";
                }
            }
            else throw new InvalidDataException();
            workspace.QueueLineNotification(draft.Recipient, title, next.Token, type);
            proposals[user] = next;
            return next.Ready == null ? "請依提案問題補充畫面內容。" : "請核對提案，確認後才會派工。";
        }
        catch (Exception e)
        {
            log.LogWarning("Media proposal {Task} stopped: {Type}", task.TaskId, e.GetType().Name);
            return "提案服務未完成，未派工。請稍後重試。";
        }
        finally
        {
            caps.RevokeSessionGrants(session.SessionId);
            sessions.CloseSession(session.SessionId, "LINE media proposal finished");
        }
    }
}
