using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace LineWorker;

/// <summary>
/// LINE Webhook 接收器
///
/// 獨立的 HTTP listener，接收 LINE Platform 的 webhook 事件。
/// 收到的訊息存入 InboundQueue，供 InboundDispatcher 消費並送入 Broker。
///
/// 訊息類型：
/// - text：文字訊息（審批回覆、指令）
/// - audio：語音訊息（需後續 STT 處理）
/// - image/video/file：媒體訊息（暫記錄 messageId，不自動下載）
/// </summary>
public class WebhookReceiver : IDisposable
{
    private readonly HttpListener _listener;
    private readonly LineApiClient _lineApi;
    private readonly HttpClient _httpClient = new();
    private readonly ILogger _logger;
    private readonly string _audioTempPath;
    private readonly string _brokerApiUrl;

    /// <summary>入站訊息佇列，供外部消費</summary>
    public ConcurrentQueue<InboundMessage> InboundQueue { get; } = new();

    /// <summary>訊息到達時觸發</summary>
    public event Action? OnMessageReceived;

    public WebhookReceiver(int port, string host, LineApiClient lineApi, string audioTempPath, string brokerApiUrl, ILogger logger)
    {
        _lineApi = lineApi;
        _logger = logger;
        _audioTempPath = audioTempPath;
        _brokerApiUrl = brokerApiUrl.TrimEnd('/');

        Directory.CreateDirectory(audioTempPath);

        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://{host}:{port}/webhook/line/");
        _listener.Prefixes.Add($"http://{host}:{port}/api/v1/artifacts/download/");
    }

    /// <summary>啟動 Webhook 監聽</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        _listener.Start();
        _logger.LogInformation("LINE Webhook receiver listening on {Prefixes}", _listener.Prefixes.First());

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var context = await _listener.GetContextAsync().WaitAsync(ct);
                _ = Task.Run(() => HandleRequest(context, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Webhook listener error");
            }
        }

        _listener.Stop();
    }

    private async Task HandleRequest(HttpListenerContext context, CancellationToken ct)
    {
        var request = context.Request;
        var response = context.Response;

        try
        {
            if (request.Url?.AbsolutePath.StartsWith("/api/v1/artifacts/download/", StringComparison.OrdinalIgnoreCase) == true)
            {
                await ProxyArtifactDownloadAsync(request, response, ct);
                return;
            }

            // LINE 的 verify 請求（空 body）直接回 200
            if (request.HttpMethod != "POST")
            {
                response.StatusCode = 200;
                response.Close();
                return;
            }

            using var buffer = new MemoryStream();
            await request.InputStream.CopyToAsync(buffer, ct);
            var body = buffer.GetBuffer().AsMemory(0, checked((int)buffer.Length));
            if (!await AcceptSignedWebhook(body, request.Headers["X-Line-Signature"], ct))
            {
                _logger.LogWarning("Invalid webhook signature, rejecting");
                response.StatusCode = 403;
                return;
            }

            response.StatusCode = 200;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Webhook handler error");
            response.StatusCode = 500;
        }
        finally
        {
            response.Close();
        }
    }

    private async Task ProxyArtifactDownloadAsync(HttpListenerRequest request, HttpListenerResponse response, CancellationToken ct)
    {
        if (request.HttpMethod is not ("GET" or "HEAD"))
        {
            response.StatusCode = 405;
            return;
        }

        var pathAndQuery = request.Url?.PathAndQuery ?? string.Empty;
        if (string.IsNullOrWhiteSpace(pathAndQuery))
        {
            response.StatusCode = 404;
            return;
        }

        try
        {
            using var fetch = new HttpRequestMessage(request.HttpMethod=="HEAD"?HttpMethod.Head:HttpMethod.Get,_brokerApiUrl+pathAndQuery);
            if (System.Net.Http.Headers.RangeHeaderValue.TryParse(request.Headers["Range"],out var range))
                fetch.Headers.Range=range;
            using var upstream = await _httpClient.SendAsync(fetch,HttpCompletionOption.ResponseHeadersRead,ct);
            response.StatusCode = (int)upstream.StatusCode;

            if (upstream.Content.Headers.ContentType != null)
                response.ContentType = upstream.Content.Headers.ContentType.ToString();
            if (upstream.Content.Headers.ContentDisposition != null)
                response.Headers["Content-Disposition"] = upstream.Content.Headers.ContentDisposition.ToString();
            if (upstream.Content.Headers.ContentLength.HasValue)
                response.ContentLength64 = upstream.Content.Headers.ContentLength.Value;
            if(upstream.Content.Headers.ContentRange is {} cr) response.Headers["Content-Range"]=cr.ToString();
            if(upstream.Headers.AcceptRanges.Contains("bytes")) response.Headers["Accept-Ranges"]="bytes";

            if(request.HttpMethod=="HEAD")return;
            await using var upstreamStream = await upstream.Content.ReadAsStreamAsync(ct);
            await upstreamStream.CopyToAsync(response.OutputStream, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Artifact download proxy failed ({ErrorType})",ex.GetType().Name);
            response.StatusCode = 502;
        }
    }

    private async Task<bool> AcceptSignedWebhook(ReadOnlyMemory<byte> body, string? signature, CancellationToken ct)
    {
        // Verify the exact bytes LINE signed, before any decoding or normalization.
        if (string.IsNullOrEmpty(signature) || !_lineApi.ValidateSignature(body.Span, signature)) return false;
        await ParseAndEnqueue(Encoding.UTF8.GetString(body.Span), ct);
        return true;
    }

    private async Task ParseAndEnqueue(string body, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("events", out var events))
            return;

        foreach (var evt in events.EnumerateArray())
        {
            var type = evt.GetProperty("type").GetString();
            if (type == "postback"){
                if (!evt.TryGetProperty("source", out var origin) || origin.ValueKind != JsonValueKind.Object ||
                    !evt.TryGetProperty("postback", out var payload) || payload.ValueKind != JsonValueKind.Object ||
                    !payload.TryGetProperty("data", out var postbackData) || postbackData.ValueKind != JsonValueKind.String)
                    continue;
                var data = postbackData.GetString()!;
                if (data.StartsWith("work:", StringComparison.Ordinal))
                {
                    var button = Regex.Match(data, @"\Awork:(confirm|cancel):([0-9a-f]{32})\z");
                    if (!button.Success ||
                        (evt.TryGetProperty("deliveryContext", out var delivery) &&
                            (delivery.ValueKind != JsonValueKind.Object || !delivery.TryGetProperty("isRedelivery", out var retry) ||
                             retry.ValueKind != JsonValueKind.False)) ||
                        !origin.TryGetProperty("type", out var kind) || kind.ValueKind != JsonValueKind.String || !kind.ValueEquals("user") ||
                        !origin.TryGetProperty("userId", out var user) || user.ValueKind != JsonValueKind.String ||
                        !WorkPackageButton.IsUser(user.GetString()!) ||
                        !evt.TryGetProperty("timestamp", out var stamp) || stamp.ValueKind != JsonValueKind.Number ||
                        !stamp.TryGetInt64(out var clickMs) || clickMs <= 0)
                        continue;

                    InboundQueue.Enqueue(new InboundMessage
                    {
                        UserId = user.GetString()!,
                        IsDirect = true,
                        Type = InboundMessageType.WorkPackage,
                        WorkPackage = new WorkPackageButton(button.Groups[2].Value, button.Groups[1].Value),
                        Timestamp = clickMs
                    });
                    OnMessageReceived?.Invoke();
                    continue;
                }
                if (data.StartsWith("media:proposal:", StringComparison.Ordinal))
                {
                    var action = Regex.Match(data, @"\Amedia:proposal:([0-9a-f]{32}):(confirm|cancel|subject|scene|action)\z");
                    if (!action.Success || origin.GetProperty("type").GetString() != "user" ||
                        !origin.TryGetProperty("userId", out var sender) || string.IsNullOrWhiteSpace(sender.GetString()))
                        continue;

                    var clickedAt = evt.TryGetProperty("timestamp", out var time) && time.ValueKind == JsonValueKind.Number &&
                        time.TryGetInt64(out var value) ? value : 0;
                    if (action.Groups[2].Value == "confirm" && clickedAt <= 0)
                        continue;

                    InboundQueue.Enqueue(new InboundMessage
                    {
                        UserId = sender.GetString()!,
                        IsDirect = true,
                        Type = InboundMessageType.MediaProposal,
                        ProposalToken = action.Groups[1].Value,
                        Text = action.Groups[2].Value,
                        Timestamp = clickedAt
                    });
                    OnMessageReceived?.Invoke();
                    continue;
                }
                if(origin.GetProperty("type").GetString()=="user" && origin.TryGetProperty("userId",out var photoUser) &&
                   System.Text.RegularExpressions.Regex.IsMatch(data,@"\Aphoto:use:[0-9a-f]{32}\z")){
                    InboundQueue.Enqueue(new InboundMessage {UserId=photoUser.GetString()!,IsDirect=true,
                        Type=InboundMessageType.PhotoConsent,Text=data["photo:use:".Length..]});
                    OnMessageReceived?.Invoke();continue;
                }
                if(origin.GetProperty("type").GetString()=="user" && origin.TryGetProperty("userId",out var owner) &&
                   System.Text.RegularExpressions.Regex.IsMatch(data,@"\Amedia:approve:(task_[A-F0-9]+_[A-F0-9]+)\z"))
                    InboundQueue.Enqueue(new InboundMessage { UserId=owner.GetString()!, IsDirect=true, IsMediaApprovalPostback=true,
                        Type=InboundMessageType.Text,Text="/確認媒體 "+data["media:approve:".Length..],
                        Timestamp=evt.TryGetProperty("timestamp",out var buttonTime) && buttonTime.TryGetInt64(out var ms)?ms:0 });
                continue;
            }
            if (type != "message") continue;

            var message = evt.GetProperty("message");
            var messageType = message.GetProperty("type").GetString();
            var messageId = message.GetProperty("id").GetString() ?? "";
            var replyToken = evt.TryGetProperty("replyToken", out var rt) ? rt.GetString() : null;

            var source = evt.GetProperty("source");
            var userId = source.TryGetProperty("userId", out var uid) ? uid.GetString() ?? "" : "";

            var timestamp = evt.TryGetProperty("timestamp", out var ts) ? ts.GetInt64() : 0;

            switch (messageType)
            {
                case "text":
                    var text = message.GetProperty("text").GetString() ?? "";
                    if (WorkPackageButton.IsReservedText(text)) continue;
                    InboundQueue.Enqueue(new InboundMessage
                    {
                        MessageId = messageId,
                        UserId = userId,
                        Type = InboundMessageType.Text,
                        IsDirect = source.TryGetProperty("type",out var sourceType) && sourceType.GetString()=="user",
                        Text = text,
                        ReplyToken = replyToken,
                        Timestamp = timestamp
                    });
                    _logger.LogInformation("Inbound text from {User}, messageId={Id}", userId, messageId);
                    break;

                case "image":
                    if(source.GetProperty("type").GetString()=="user" && userId.Length>0 &&
                       message.TryGetProperty("contentProvider",out var provider) && provider.GetProperty("type").GetString()=="line")
                        InboundQueue.Enqueue(new InboundMessage {UserId=userId,MessageId=messageId,IsDirect=true,
                            Type=InboundMessageType.Image,Timestamp=timestamp,ReplyToken=replyToken});
                    break;
                case "audio":
                    // 下載音訊檔案到暫存
                    var audioPath = await DownloadAudioAsync(messageId, ct);
                    InboundQueue.Enqueue(new InboundMessage
                    {
                        MessageId = messageId,
                        UserId = userId,
                        Type = InboundMessageType.Audio,
                        AudioFilePath = audioPath,
                        ReplyToken = replyToken,
                        Timestamp = timestamp
                    });
                    _logger.LogInformation("Inbound audio from {User}: {Path}", userId, audioPath ?? "download_failed");
                    break;

                default:
                    InboundQueue.Enqueue(new InboundMessage
                    {
                        MessageId = messageId,
                        UserId = userId,
                        Type = InboundMessageType.Other,
                        Text = $"[{messageType} message, id={messageId}]",
                        ReplyToken = replyToken,
                        Timestamp = timestamp
                    });
                    _logger.LogInformation("Inbound {Type} from {User}, messageId={Id}", messageType, userId, messageId);
                    break;
            }

            OnMessageReceived?.Invoke();
        }
    }

    private async Task<string?> DownloadAudioAsync(string messageId, CancellationToken ct)
    {
        try
        {
            var (data, contentType, error) = await _lineApi.GetMessageContentAsync(messageId, ct);
            if (data == null)
            {
                _logger.LogWarning("Failed to download audio {Id}: {Error}", messageId, error);
                return null;
            }

            var ext = contentType switch
            {
                "audio/m4a" => ".m4a",
                "audio/mp4" => ".m4a",
                "audio/mpeg" => ".mp3",
                _ => ".m4a"
            };

            var filePath = Path.Combine(_audioTempPath, $"{messageId}{ext}");
            await File.WriteAllBytesAsync(filePath, data, ct);
            return filePath;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Audio download error for {Id}", messageId);
            return null;
        }
    }

    public void Dispose()
    {
        _listener.Close();
        _httpClient.Dispose();
    }
}

/// <summary>入站訊息</summary>
public class InboundMessage
{
    internal WorkPackageButton? WorkPackage { get; init; }
    public bool IsDirect { get; set; }
    public string MessageId { get; set; } = "";
    public string UserId { get; set; } = "";
    public InboundMessageType Type { get; set; }
    public string? ProposalToken { get; set; }
    public bool IsMediaApprovalPostback { get; set; }
    public string? Text { get; set; }
    public string? AudioFilePath { get; set; }
    public string? ReplyToken { get; set; }
    public long Timestamp { get; set; }
}

public enum InboundMessageType
{
    Text,
    Audio,
    Image,
    PhotoConsent,
    Other,
    MediaProposal,
    WorkPackage
}

internal sealed record WorkPackageButton(string Token, string Decision)
{
    public string Command => $"/工作包 {Token} {Decision}";
    public static bool IsUser(string id) => Regex.IsMatch(id, @"\AU[0-9a-fA-F]{32}\z");
    public static bool IsReservedText(string text) =>
        Regex.IsMatch(text, @"\A[\s\p{Cf}\p{Cc}]*(?:[/／]\s*工作包|work:(?:confirm|cancel):)");
}
