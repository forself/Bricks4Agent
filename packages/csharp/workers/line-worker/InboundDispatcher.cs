using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BrokerCore.Services;
using Microsoft.Extensions.Logging;

namespace LineWorker;

/// <summary>
/// Dispatches inbound LINE messages.
///
/// Responsibilities:
/// - handle approval replies
/// - forward normal messages to the broker high-level coordinator
/// - route local slash commands
/// - accept future audio/STT expansion
/// </summary>
public class InboundDispatcher
{
    private readonly WebhookReceiver _receiver;
    private readonly LineApiClient _lineApi;
    private readonly HttpClient _httpClient;
    private readonly ILogger _logger;
    private readonly string _brokerApiUrl;
    private readonly HashSet<string> _allowedUserIds;
    private readonly Dictionary<string, PendingApproval> _pendingApprovals = new();
    private readonly object _approvalLock = new();
    private readonly TimeSpan _notificationPollInterval;
    private DateTime _lastNotificationPollAt = DateTime.MinValue;
    private readonly Dictionary<string,(string Prefix,DateTime Until)> _mediaDrafts = new();
    private readonly Dictionary<string,(string Key,string Id,DateTime Until)> _photoOffers=new();
    private readonly TimeProvider _clock;
    private readonly Dictionary<string, ProposalDraft> _proposals = new();
    private readonly Dictionary<string, DateTimeOffset> _deliveredProposals = new();
    private readonly Dictionary<string, WorkPackagePreview> _workPackages = new();
    private readonly Dictionary<string, DateTimeOffset> _deliveredWorkPackages = new();

    private sealed record WorkPackagePreview(string Token, DateTimeOffset SentAt, DateTimeOffset Until);

    private sealed record ProposalDraft(string Token, string Kind, string? Field, DateTimeOffset Until)
    {
        public bool Allows(string? action) => action switch
        {
            "cancel" => true,
            "confirm" => Kind is "image" or "video",
            "subject" or "scene" => Kind is "image" or "video" || Kind == action,
            "action" => Kind is "video" or "action",
            _ => false
        };
    }

    static object ActionButton(object action) => new {type="button",height="sm",action};
    static object Choice(string label) => ActionButton(new {type="message",label,text=label});
    static object Card(string title,params object[] choices) => new {type="flex",
        altText=title.Length<=300 ? title : title[..(char.IsHighSurrogate(title[298]) ? 298 : 299)]+"…",
        contents=new {type="bubble",body=new {type="box",layout="vertical",contents=new object[]{
            new {type="text",text=title,weight="bold",wrap=true}
        }.Concat(choices).ToArray()}}};

    private static object ProposalButton(string token, string action, string label)
    {
        var data = $"media:proposal:{token}:{action}";
        return action is "confirm" or "cancel"
            ? ActionButton(new { type = "postback", label, data, displayText = label })
            : ActionButton(new { type = "postback", label, data, inputOption = "openKeyboard" });
    }

    private static object QuestionCard(string token, string field, string title) => Card(title,
        ProposalButton(token, field, "重新填寫"), ProposalButton(token, "cancel", "取消提案"));

    private bool IsAllowedUser(string userId) => _allowedUserIds.Count == 0 || _allowedUserIds.Contains(userId);

    private async Task PushWorkPackage(string userId, JsonElement data, JsonElement tokenValue, string? priorToken, CancellationToken ct)
    {
        // Media entry points can be public. That exception never extends to work package decisions.
        if (!IsAllowedUser(userId))
        {
            await _lineApi.PushTextMessageAsync(userId, "此帳號未獲授權操作工作包，請聯絡管理員。", ct);
            return;
        }
        var token = tokenValue.ValueKind == JsonValueKind.String ? tokenValue.GetString() : null;
        // A repeated /process response must never reactivate an old decision.
        if (token != null && _deliveredWorkPackages.ContainsKey(token)) return;
        _workPackages.Remove(userId);

        var preview = data.TryGetProperty("reply", out var reply) && reply.ValueKind == JsonValueKind.String
            ? reply.GetString() : null;
        if (token == null || !Regex.IsMatch(token, @"\A[0-9a-f]{32}\z") ||
            string.IsNullOrWhiteSpace(preview) || preview.Length > 4600 ||
            preview.Contains(token, StringComparison.OrdinalIgnoreCase) ||
            (priorToken != null && preview.Contains(priorToken, StringComparison.OrdinalIgnoreCase)) ||
            (data.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null))
        {
            await _lineApi.PushTextMessageAsync(userId, "工作包預覽不完整，請重新提出請求。", ct);
            return;
        }

        // Never truncate a preview or send the controls together with an unacknowledged preview.
        var until = _clock.GetUtcNow().AddMinutes(10);
        var sent = await _lineApi.PushTextMessageAsync(userId, preview, ct);
        if (!sent.Success)
        {
            _logger.LogWarning("LINE work package preview delivery failed.");
            return;
        }

        object Button(string action, string label) => ActionButton(new
        {
            type = "postback", label, data = $"work:{action}:{token}", displayText = label
        });
        var card = Card("請核對上方工作包的完整內容。", Button("confirm", "確認工作包"), Button("cancel", "取消工作包"));
        var sentAt = _clock.GetUtcNow();
        var buttons = await _lineApi.PushMessagesAsync(userId, [card], ct);
        if (!buttons.Success)
        {
            _logger.LogWarning("LINE work package buttons delivery failed.");
            return;
        }

        _deliveredWorkPackages[token] = until;
        _workPackages[userId] = new WorkPackagePreview(token, sentAt, until);
    }

    private async Task HandleWorkPackage(InboundMessage message, CancellationToken ct)
    {
        if (!message.IsDirect || !IsAllowedUser(message.UserId) || message.WorkPackage is not { } button || _workerAuthService == null ||
            !_workPackages.TryGetValue(message.UserId, out var current) || current.Token != button.Token)
            return;

        var now = _clock.GetUtcNow();
        if (now >= current.Until || message.Timestamp < current.SentAt.ToUnixTimeMilliseconds() ||
            message.Timestamp >= current.Until.ToUnixTimeMilliseconds() ||
            message.Timestamp > now.AddSeconds(30).ToUnixTimeMilliseconds())
            return;

        // RunAsync is the sole consumer. Consume before I/O, even when the Broker reply is lost.
        _workPackages.Remove(message.UserId);
        await ForwardToBrokerAndReply(message, button.Command, ct, message.Timestamp, sensitiveToken: button.Token);
    }

    private async Task<(bool Success, string? Error)> PushProposal(
        string userId, string type, string title, string token, CancellationToken ct)
    {
        var kind = type switch
        {
            "media_question_subject" => "subject",
            "media_question_scene" => "scene",
            "media_question_action" => "action",
            "media_proposal_image" => "image",
            "media_proposal_video" => "video",
            _ => null
        };
        var question = kind is "subject" or "scene" or "action";
        if (kind == null || !Regex.IsMatch(token, @"\A[0-9a-f]{32}\z") ||
            !Regex.IsMatch(userId, @"\AU[0-9a-fA-F]{32}\z") || string.IsNullOrWhiteSpace(title) ||
            title.Length > (question ? 250 : 400) || title.Contains(token, StringComparison.Ordinal))
            return (false, "Invalid media proposal notification.");

        // A retried notification acknowledgement must not reactivate an answered or superseded card.
        if (_deliveredProposals.ContainsKey(token))
            return (true, null);

        object card;
        if (question)
        {
            card = QuestionCard(token, kind, title);
        }
        else
        {
            var buttons = new List<object>
            {
                ProposalButton(token, "confirm", "確認派工"),
                ProposalButton(token, "subject", "修改主體"),
                ProposalButton(token, "scene", "修改場景")
            };
            if (kind == "video") buttons.Add(ProposalButton(token, "action", "修改動作"));
            buttons.Add(ProposalButton(token, "cancel", "取消提案"));
            card = Card(title, buttons.ToArray());
        }

        _proposals.Remove(userId);
        _mediaDrafts.Remove(userId);
        var result = await _lineApi.PushMessagesAsync(userId, [card], ct);
        if (!result.Success) return (false, "LINE media proposal delivery failed.");

        var until = _clock.GetUtcNow().AddMinutes(10);
        _deliveredProposals[token] = until;
        _proposals[userId] = new ProposalDraft(token, kind, question ? kind : null, until);
        return (true, null);
    }

    private async Task<bool> HandleProposal(InboundMessage message, Func<object, Task> show, CancellationToken ct)
    {
        var button = message.Type == InboundMessageType.MediaProposal;
        if (message.IsMediaApprovalPostback || (!button && message.Type != InboundMessageType.Text)) return false;
        var user = message.UserId;
        var raw = message.Text ?? "";
        var text = raw.Trim();
        if (!button && raw is "常用請求" or "生成圖片" or "生成短片" or "拍照生成 VR" or "地標生成 VR")
        {
            _proposals.Remove(user);
            return false;
        }

        if (!_proposals.TryGetValue(user, out var draft) || (button && draft.Token != message.ProposalToken))
        {
            if (button) await show(Card("這張卡片已失效，請使用最新的提案。", Choice("常用請求")));
            return button;
        }
        if (draft.Until <= _clock.GetUtcNow())
        {
            _proposals.Remove(user);
            await show(Card("提案已逾時，請重新提出請求。", Choice("常用請求")));
            return true;
        }

        string response;
        if (button)
        {
            if (!draft.Allows(raw)) return true;
            if (raw is not ("confirm" or "cancel"))
            {
                _proposals[user] = draft with { Field = raw };
                var label = raw switch { "subject" => "主體", "scene" => "場景", _ => "動作" };
                await show(QuestionCard(draft.Token, raw, $"請輸入{label}（單行 1 至 100 字）。"));
                return true;
            }
            response = raw;
        }
        else if (raw is "取消提案" or "取消生成")
        {
            response = "cancel";
        }
        else
        {
            if (draft.Field == null) return false;
            if (text.Length is < 1 or > 100 || raw.Any(char.IsControl) || raw.Contains('\u2028') || raw.Contains('\u2029') ||
                text[0] is '/' or '?' or '／' or '？')
            {
                await show(QuestionCard(draft.Token, draft.Field, "請輸入單行 1 至 100 字的描述，不要輸入指令。"));
                return true;
            }
            response = $"{draft.Field} {text}";
        }

        _proposals.Remove(user);
        await ForwardToBrokerAndReply(message, $"/媒體提案 {draft.Token} {response}", ct, message.Timestamp, sensitiveToken: draft.Token);
        return true;
    }

    private async Task<bool> MediaMenu(InboundMessage m,CancellationToken ct){
        if(!m.IsDirect || string.IsNullOrEmpty(m.UserId)) return false;
        var t=m.Text?.Trim()??"";
        foreach(var expired in _mediaDrafts.Where(p=>p.Value.Until<=DateTime.UtcNow).Select(p=>p.Key).ToArray()) _mediaDrafts.Remove(expired);
        foreach(var expired in _photoOffers.Where(p=>p.Value.Until<=DateTime.UtcNow).Select(p=>p.Key).ToArray()) _photoOffers.Remove(expired);
        async Task Show(object card){
            var result=await _lineApi.PushMessagesAsync(m.UserId,[card],ct);
            if(!result.Success) _logger.LogWarning("LINE media menu delivery failed.");
        }
        if (await HandleProposal(m, Show, ct)) return true;
        if(m.Type is InboundMessageType.Image or InboundMessageType.PhotoConsent){
            var id=m.MessageId;
            if(m.Type==InboundMessageType.PhotoConsent){
                if(!_photoOffers.TryGetValue(m.UserId,out var offer)||offer.Key!=t){
                    await Show(Card("這個照片選擇已失效，請重新選圖。",Choice("拍照生成 VR")));return true;
                }
                id=offer.Id;
            }else if(!_mediaDrafts.TryGetValue(m.UserId,out var draft)||draft.Prefix!="photo"){
                if(_photoOffers.Count>=1024 && !_photoOffers.ContainsKey(m.UserId)){
                    await Show(Card("請先選擇拍照功能，再傳送照片。",Choice("拍照生成 VR")));return true;
                }
                var key=Guid.NewGuid().ToString("N");_photoOffers[m.UserId]=(key,id,DateTime.UtcNow.AddMinutes(10));
                await Show(Card("要使用這張照片生成 VR 嗎？點選後才會讀圖，十分鐘內有效。",
                    ActionButton(new {type="postback",label="使用這張照片",data="photo:use:"+key})));return true;
            }
            _mediaDrafts.Remove(m.UserId);
            _photoOffers.Remove(m.UserId);
            try{
                var (bytes,preview)=await _lineApi.GetPhotoAsync(id,ct);
                if(bytes!=null){await ForwardToBrokerAndReply(m,"/照片VR",ct,m.Timestamp,bytes,preview);return true;}
            }catch(HttpRequestException){ }catch(OperationCanceledException) when(!ct.IsCancellationRequested){ }
            await Show(Card("未取得可用照片，請重新選圖。",Choice("拍照生成 VR")));return true;
        }
        if(m.Type!=InboundMessageType.Text)return false;
        if(t is "拍照生成 VR" or "/照片VR" or "/拍照VR"){
            _photoOffers.Remove(m.UserId);
            _mediaDrafts[m.UserId]=("photo",DateTime.UtcNow.AddMinutes(10));
            await Show(new {type="text",text="請在 10 分鐘內拍一張能看到地面與周圍環境的照片，或從相簿選一張。本機將建立可走動的立體場景；未拍到的地方為推估，照片不會送到雲端模型。",quickReply=new {items=new object[]{
                new {type="action",action=new {type="camera",label="拍照"}},new {type="action",action=new {type="cameraRoll",label="選擇照片"}},
                new {type="action",action=new {type="message",label="取消",text="取消生成"}}}}});
            return true;
        }
        if(t is "常用請求" or "生成圖片" or "生成短片" or "地標生成 VR"){
            _mediaDrafts.Remove(m.UserId);
            if(t=="常用請求") await Show(Card("常用請求",Choice("生成圖片"),Choice("生成短片"),Choice("拍照生成 VR"),Choice("地標生成 VR"),
                ActionButton(new {type="message",label="街廓合成：學勤路 × 北商",text="/街廓合成"})));
            else if(t=="地標生成 VR"){
                _mediaDrafts[m.UserId]=("/街景VR ",DateTime.UtcNow.AddMinutes(10));
                await Show(Card("請輸入地標名稱或地址；同名地標請加上城市。例如：國立臺灣博物館",Choice("取消生成")));
            }else if(t=="生成短片"){
                _mediaDrafts[m.UserId]=("seconds",DateTime.UtcNow.AddMinutes(10));
                await Show(Card("選擇影片秒數",Enumerable.Range(0,5).Select(i=>(object)new {type="box",layout="horizontal",
                    contents=new[]{Choice($"{i*2+1} 秒"),Choice($"{i*2+2} 秒")}}).ToArray()));
            }else{
                _mediaDrafts[m.UserId]=("/圖片 ",DateTime.UtcNow.AddMinutes(10));
                await Show(Card("請輸入圖片描述",Choice("取消生成")));
            }
            return true;
        }
        if(!_mediaDrafts.TryGetValue(m.UserId,out var d)) return false;
        if(t=="取消生成"){_mediaDrafts.Remove(m.UserId);await Show(Card("已取消",Choice("常用請求")));return true;}
        if(t.StartsWith('/') || t.StartsWith('?')){_mediaDrafts.Remove(m.UserId);return false;}
        if(d.Prefix=="seconds"){
            if(!Enumerable.Range(1,10).Any(i=>t==$"{i} 秒")){
                await Show(Card("請先選擇影片秒數",Choice("生成短片"),Choice("取消生成")));return true;}
            _mediaDrafts[m.UserId]=("/影片 "+t.Split(' ')[0]+" ",DateTime.UtcNow.AddMinutes(10));
            await Show(Card($"已選 {t}，請輸入影片描述",Choice("取消生成")));return true;
        }
        if(d.Prefix=="photo"){await Show(Card("請傳送照片，而不是文字。",Choice("取消生成")));return true;}
        _mediaDrafts.Remove(m.UserId);
        await ForwardToBrokerAndReply(m,d.Prefix+t,ct);return true;
    }
    private readonly string _workerType;
    private readonly string _workerKeyId;
    private readonly string _workerSharedSecret;
    private readonly WorkerIdentityAuthService? _workerAuthService;

    public InboundDispatcher(
        WebhookReceiver receiver,
        LineApiClient lineApi,
        string allowedUserIdsCsv,
        string brokerApiUrl,
        ILogger logger,
        TimeSpan? notificationPollInterval = null,
        string workerType = "line-worker",
        string workerKeyId = "",
        string workerSharedSecret = "",HttpMessageHandler? brokerHandler=null, TimeProvider? timeProvider = null)
    {
        _receiver = receiver;
        _lineApi = lineApi;
        _logger = logger;
        _clock = timeProvider ?? TimeProvider.System;
        _brokerApiUrl = brokerApiUrl.TrimEnd('/');
        _notificationPollInterval = notificationPollInterval ?? TimeSpan.FromSeconds(5);
        _httpClient = brokerHandler==null?new HttpClient():new HttpClient(brokerHandler);
        _httpClient.Timeout=TimeSpan.FromSeconds(120);
        _allowedUserIds = new HashSet<string>(
            (allowedUserIdsCsv ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            StringComparer.OrdinalIgnoreCase);
        _workerType = workerType;
        _workerKeyId = workerKeyId;
        _workerSharedSecret = workerSharedSecret;
        if (!string.IsNullOrWhiteSpace(_workerKeyId) && !string.IsNullOrWhiteSpace(_workerSharedSecret))
        {
            _workerAuthService = new WorkerIdentityAuthService(new WorkerIdentityAuthOptions(), new WorkerAuthNonceStore());
        }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        _logger.LogInformation("InboundDispatcher started (broker={Broker})", _brokerApiUrl);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (_receiver.InboundQueue.TryDequeue(out var message))
                {
                    await ProcessMessage(message, ct);
                }
                else
                {
                    await Task.Delay(200, ct);
                }

                if (DateTime.UtcNow - _lastNotificationPollAt >= _notificationPollInterval)
                {
                    _lastNotificationPollAt = DateTime.UtcNow;
                    await DispatchPendingNotifications(ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void RegisterApproval(string approvalKey, string requestId, string description)
    {
        lock (_approvalLock)
        {
            _pendingApprovals[approvalKey] = new PendingApproval
            {
                ApprovalKey = approvalKey,
                RequestId = requestId,
                Description = description,
                CreatedAt = DateTime.UtcNow
            };
        }
    }

    public ApprovalResult? GetApprovalResult(string approvalKey)
    {
        lock (_approvalLock)
        {
            if (_pendingApprovals.TryGetValue(approvalKey, out var pending) && pending.Result != null)
            {
                _pendingApprovals.Remove(approvalKey);
                return pending.Result;
            }
        }

        return null;
    }

    private async Task ProcessMessage(InboundMessage message, CancellationToken ct)
    {
        // A decision is never a media draft answer, a slash command, or a generic approval.
        if (message.Type == InboundMessageType.WorkPackage)
        {
            await HandleWorkPackage(message, ct);
            return;
        }
        if (message.Text != null && WorkPackageButton.IsReservedText(message.Text)) return;
        var verb=message.Text?.Trim().Split((char[]?)null,2,StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.ToLowerInvariant();
        if (verb is "/clear" or "/status" && !string.Equals(message.Text, verb, StringComparison.OrdinalIgnoreCase))
            return;
        // The internal proposal command can only be assembled from a delivered card in a private chat.
        if (verb == "/媒體提案" || (message.Type == InboundMessageType.MediaProposal &&
            (!message.IsDirect || string.IsNullOrWhiteSpace(message.UserId)))) return;
        if(await MediaMenu(message,ct)) return;
        if(!message.IsDirect && verb is "/圖片" or "/image" or "/影片" or "/video" or "/街廓合成" or "/確認媒體" or "/街景vr" or "/地標vr" or "/lumiere" or "/照片vr" or "/拍照vr")return;
        var privateMedia=message.IsDirect && message.Type==InboundMessageType.Text &&
            verb is "/圖片" or "/image" or "/影片" or "/video" or "/街景vr" or "/地標vr" or "/lumiere" or "/街廓合成" or "/確認媒體" or "/verify";
        if (!IsAllowedUser(message.UserId) && !privateMedia)
        {
            _logger.LogWarning("Ignoring message from non-whitelisted user {UserId}", message.UserId);
            return;
        }

        var text = message.Type switch
        {
            InboundMessageType.Text => message.Text ?? "",
            InboundMessageType.Audio => await ProcessAudio(message, ct),
            _ => message.Text ?? ""
        };

        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var trimmed = text.Trim().ToLowerInvariant();
        if (TryHandleApproval(trimmed, message))
        {
            return;
        }

        if (text.Trim().StartsWith("/"))
        {
            await HandleCommand(text.Trim(), message, ct);
            return;
        }

        await ForwardToBrokerAndReply(message, text, ct);
    }

    private async Task ForwardToBrokerAndReply(InboundMessage message, string text, CancellationToken ct,long? eventMs=null,byte[]? photo=null,bool preview=false,
        string? sensitiveToken = null)
    {
        var userId = message.UserId;
        _logger.LogInformation("Forwarding message from {User} to Broker", userId[..Math.Min(8, userId.Length)]);
        string HideToken(string value) => sensitiveToken == null ? value : value.Replace(sensitiveToken, "[已隱藏]", StringComparison.OrdinalIgnoreCase);

        try
        {
            var requestBody = JsonSerializer.Serialize(new { user_id = userId, message = text, event_ms=eventMs, photo, preview });
            using var request = CreateSignedRequest(HttpMethod.Post, "/api/v1/high-level/line/process", requestBody);
            using var response = await _httpClient.SendAsync(request, ct);
            var responseBody = await response.Content.ReadAsStringAsync(ct);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogError("Broker returned {Status} for LINE process.", response.StatusCode);
                await _lineApi.PushTextMessageAsync(userId, "抱歉，AI 服務暫時無法回應，請稍後再試。", ct);
                return;
            }

            using var doc = JsonDocument.Parse(responseBody);
            string? reply = null;
            var followUpMessages = new List<string>();
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
                data.TryGetProperty("work_package_token", out var token) && token.ValueKind != JsonValueKind.Null)
            {
                if (_workerAuthService != null && message.IsDirect && WorkPackageButton.IsUser(userId) &&
                    (!doc.RootElement.TryGetProperty("success", out var ok) || ok.ValueKind == JsonValueKind.True))
                    await PushWorkPackage(userId, data, token, sensitiveToken, ct);
                return;
            }
            if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("reply", out var nestedReply))
            {
                reply = nestedReply.GetString();
                if (data.TryGetProperty("follow_up_messages", out var followUps) &&
                    followUps.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in followUps.EnumerateArray())
                    {
                        var followUpText = item.GetString();
                        if (!string.IsNullOrWhiteSpace(followUpText))
                        {
                            followUpMessages.Add(followUpText.Trim());
                        }
                    }
                }
            }
            else if (doc.RootElement.TryGetProperty("reply", out var directReply))
            {
                reply = directReply.GetString();
            }

            if (string.IsNullOrWhiteSpace(reply))
            {
                reply = "系統目前沒有產生可回覆內容，請稍後再試。";
            }

            reply = HideToken(reply);
            if (reply.Length > 4900)
            {
                reply = reply[..4900] + "\n\n... (內容已截斷)";
            }

            var allMessages = new List<string> { reply };
            foreach (var followUp in followUpMessages.Where(item => !string.IsNullOrWhiteSpace(item)).Take(4))
            {
                var safe = HideToken(followUp);
                allMessages.Add(safe.Length > 4900 ? safe[..4900] : safe);
            }

            var success = true;
            string? error = null;
            foreach (var outgoing in allMessages)
            {
                var (sent, sendError) = await _lineApi.PushTextMessageAsync(userId, outgoing, ct);
                if (!sent)
                {
                    success = false;
                    error = sendError;
                    break;
                }
            }
            if (success)
            {
                _logger.LogInformation(
                    "Reply sent to {User}: {Reply} (followUps={FollowUpCount})",
                    userId[..Math.Min(8, userId.Length)],
                    reply.Length > 80 ? reply[..80] + "..." : reply,
                    followUpMessages.Count);
            }
            else
            {
                _logger.LogError("Failed to send reply to {User}: {Error}", userId, error);
            }
        }
        catch (TaskCanceledException)
        {
            _logger.LogWarning("Request to Broker timed out for user {User}", userId);
            await _lineApi.PushTextMessageAsync(userId, "目前請求逾時，請稍後再試。", ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error forwarding message for user {User}", userId);
            await _lineApi.PushTextMessageAsync(userId, "系統發生未預期錯誤，請稍後再試。", ct);
        }
    }

    private async Task HandleCommand(string command, InboundMessage message, CancellationToken ct)
    {
        switch (command.ToLowerInvariant())
        {
            case "/help":
                await _lineApi.PushTextMessageAsync(
                    message.UserId,
                    string.Join('\n', new[]
                    {
                        "可用的本地指令：",
                        "/help - 查看這份說明",
                        "/clear - 清除目前對話記憶",
                        "/status - 查看 sidecar 與 broker 狀態",
                        "/圖片 窗邊的紅色陶杯",
                        "/影片 3 紅色帆船慢慢駛過湖面",
                        "/街景VR 國立臺灣博物館 - 用地標周邊圖資與可用街景製作離線 VR",
                        "/街廓合成 - 將北商校區移入學勤路，產生可離線走動與編輯的 HTML",
                        "",
                        "其他以 / 開頭的內容會直接交給 broker 高階流程。",
                        "例如：",
                        "/create 產生一份 markdown 文件，摘要目前進度",
                        "/請整理成 markdown 文件，摘要目前進度"
                    }),
                    ct);
                break;

            case "/clear":
                try
                {
                    await _httpClient.DeleteAsync($"{_brokerApiUrl}/dev/conversations/{message.UserId}", ct);
                    await _lineApi.PushTextMessageAsync(message.UserId, "目前對話記憶已清除。", ct);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to clear conversation");
                    await _lineApi.PushTextMessageAsync(message.UserId, "清除對話記憶失敗，請稍後再試。", ct);
                }
                break;

            case "/status":
                try
                {
                    var resp = await _httpClient.GetStringAsync($"{_brokerApiUrl}/dev/system/status", ct);
                    using var doc = JsonDocument.Parse(resp);
                    var status = doc.RootElement.GetProperty("status").GetString();
                    var llmOk = doc.RootElement.GetProperty("services").GetProperty("llm").GetProperty("ok").GetBoolean();
                    var model = doc.RootElement.GetProperty("services").GetProperty("llm").GetProperty("model").GetString();
                    var convs = doc.RootElement.GetProperty("database").GetProperty("active_conversations").GetInt32();

                    await _lineApi.PushTextMessageAsync(
                        message.UserId,
                        $"系統狀態：{(status == "ok" ? "正常" : "異常")}\n" +
                        $"LLM：{(llmOk ? "可用" : "不可用")} ({model})\n" +
                        $"活動對話：{convs}",
                        ct);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to get system status");
                    await _lineApi.PushTextMessageAsync(message.UserId, "目前無法取得系統狀態。", ct);
                }
                break;

            default:
                await ForwardToBrokerAndReply(message, command, ct,message.Timestamp);
                break;
        }
    }

    private bool TryHandleApproval(string text, InboundMessage message)
    {
        bool? isApproved = null;
        string? targetKey = null;

        var parts = text.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        var command = parts[0];

        if (command is "approve" or "approved" or "y" or "yes")
        {
            isApproved = true;
        }
        else if (command is "deny" or "denied" or "n" or "no")
        {
            isApproved = false;
        }
        else
        {
            return false;
        }

        if (parts.Length > 1)
        {
            targetKey = parts[1].Trim();
        }

        lock (_approvalLock)
        {
            PendingApproval? target = null;

            if (!string.IsNullOrEmpty(targetKey))
            {
                _pendingApprovals.TryGetValue(targetKey, out target);
            }
            else
            {
                target = _pendingApprovals.Values
                    .Where(p => p.Result == null)
                    .OrderBy(p => p.CreatedAt)
                    .FirstOrDefault();
            }

            if (target == null)
            {
                _logger.LogInformation("Approval-like response received with no pending approvals; forwarding to broker");
                return false;
            }

            target.Result = new ApprovalResult
            {
                Approved = isApproved.Value,
                RespondedBy = message.UserId,
                RespondedAt = DateTime.UtcNow
            };

            _logger.LogInformation(
                "Approval {Key} -> {Decision} by {User}",
                target.ApprovalKey,
                isApproved.Value ? "APPROVED" : "DENIED",
                message.UserId);
        }

        return true;
    }

    private Task<string> ProcessAudio(InboundMessage message, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(message.AudioFilePath))
        {
            _logger.LogInformation("Audio STT not yet configured, storing raw audio: {Path}", message.AudioFilePath);
            return Task.FromResult($"[audio:{message.AudioFilePath}]");
        }

        return Task.FromResult("[audio:download_failed]");
    }

    private async Task DispatchPendingNotifications(CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        foreach (var key in _proposals.Where(p => p.Value.Until <= now).Select(p => p.Key).ToArray())
            _proposals.Remove(key);
        foreach (var key in _deliveredProposals.Where(p => p.Value <= now).Select(p => p.Key).ToArray())
            _deliveredProposals.Remove(key);
        foreach (var key in _workPackages.Where(p => p.Value.Until <= now).Select(p => p.Key).ToArray())
            _workPackages.Remove(key);
        foreach (var key in _deliveredWorkPackages.Where(p => p.Value <= now).Select(p => p.Key).ToArray())
            _deliveredWorkPackages.Remove(key);

        try
        {
            using var request = CreateSignedRequest(HttpMethod.Get, "/api/v1/high-level/line/notifications/pending?limit=10");
            using var response = await _httpClient.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                return;
            }

            var responseBody = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(responseBody);
            if (!doc.RootElement.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("notifications", out var notifications) ||
                notifications.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (var notification in notifications.EnumerateArray())
            {
                var notificationId = notification.TryGetProperty("notificationId", out var idProp) ? idProp.GetString() : null;
                var userId = notification.TryGetProperty("userId", out var userProp) ? userProp.GetString() : null;
                var title = notification.TryGetProperty("title", out var titleProp) ? titleProp.GetString() ?? string.Empty : string.Empty;
                var body = notification.TryGetProperty("body", out var bodyProp) ? bodyProp.GetString() ?? string.Empty : string.Empty;
                if (string.IsNullOrWhiteSpace(notificationId) || string.IsNullOrWhiteSpace(userId))
                {
                    continue;
                }

                var type = notification.TryGetProperty("mediaType",out var mt) ? mt.GetString() : null;
                if (type?.StartsWith("media_question", StringComparison.OrdinalIgnoreCase) == true ||
                    type?.StartsWith("media_proposal", StringComparison.OrdinalIgnoreCase) == true)
                {
                    var result = await PushProposal(userId, type, title, body, ct);
                    await CompleteNotification(notificationId, result.Success ? "sent" : "failed", result.Error, ct, null);
                    continue;
                }

                var message = string.IsNullOrWhiteSpace(title) ? body : $"{title}\n\n{body}";
                if (message.Length > 4900)
                {
                    message = message[..4900];
                }

                var (success, error) = type is "image" or "video"
                    ? await _lineApi.PushMessagesAsync(userId,[new { type,
                        originalContentUrl=notification.GetProperty("contentUrl").GetString(),
                        previewImageUrl=notification.GetProperty("previewUrl").GetString() }],ct)
                    : type=="media_approval" && System.Text.RegularExpressions.Regex.IsMatch(body,@"\Atask_[A-F0-9]+_[A-F0-9]+\z")
                    ? await _lineApi.PushMessagesAsync(userId,[Card(title,ActionButton(new {type="postback",label="確認派工",
                        data="media:approve:"+body,displayText="確認派工"}))],ct)
                    : await _lineApi.PushTextMessageAsync(userId, message, ct);
                await CompleteNotification(notificationId, success ? "sent" : "failed", error, ct,
                    success && (type is "image" or "video") ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() : null);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to dispatch pending LINE notifications.");
        }
    }

    private async Task CompleteNotification(string notificationId, string status, string? error, CancellationToken ct,long? deliveredMs)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var requestBody = JsonSerializer.Serialize(new
                {
                    notification_id = notificationId,
                    status,
                    error,delivered_ms=deliveredMs
                });
                using var request = CreateSignedRequest(HttpMethod.Post, "/api/v1/high-level/line/notifications/complete", requestBody);
                using var response = await _httpClient.SendAsync(request, ct);

                if (response.IsSuccessStatusCode)
                    return;

                _logger.LogWarning(
                    "CompleteNotification failed for {NotificationId}: HTTP {StatusCode} (attempt {Attempt})",
                    notificationId, (int)response.StatusCode, attempt + 1);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "CompleteNotification exception for {NotificationId} (attempt {Attempt})",
                    notificationId, attempt + 1);
            }

            if (attempt == 0)
                await Task.Delay(2000, ct);
        }
    }

    private HttpRequestMessage CreateSignedRequest(HttpMethod method, string pathAndQuery, string body = "")
    {
        var request = new HttpRequestMessage(method, $"{_brokerApiUrl}{pathAndQuery}");
        if (method != HttpMethod.Get)
        {
            request.Content = new StringContent(body ?? string.Empty, Encoding.UTF8, "application/json");
        }

        if (_workerAuthService == null)
        {
            return request;
        }

        var pathOnly = pathAndQuery.Split('?', 2)[0];
        var timestamp = DateTimeOffset.UtcNow;
        var nonce = Guid.NewGuid().ToString("N");
        var signature = _workerAuthService.SignHttp(
            _workerType,
            _workerKeyId,
            _workerSharedSecret,
            method.Method,
            pathOnly,
            body ?? string.Empty,
            timestamp,
            nonce);

        request.Headers.Add(WorkerIdentityHeaders.WorkerType, _workerType);
        request.Headers.Add(WorkerIdentityHeaders.KeyId, _workerKeyId);
        request.Headers.Add(WorkerIdentityHeaders.Timestamp, timestamp.ToString("O"));
        request.Headers.Add(WorkerIdentityHeaders.Nonce, nonce);
        request.Headers.Add(WorkerIdentityHeaders.Signature, signature);
        return request;
    }
}

public class PendingApproval
{
    public string ApprovalKey { get; set; } = "";
    public string RequestId { get; set; } = "";
    public string Description { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public ApprovalResult? Result { get; set; }
}

public class ApprovalResult
{
    public bool Approved { get; set; }
    public string RespondedBy { get; set; } = "";
    public DateTime RespondedAt { get; set; }
}
