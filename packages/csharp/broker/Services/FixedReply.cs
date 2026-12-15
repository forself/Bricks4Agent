using BrokerCore.Contracts;
using BrokerCore.Contracts.Transport;

namespace Broker.Services;

internal static class FixedReply
{
    public static bool ValidSlot(string? value) => ReplySlot.Valid(value, allowNumericSeparators: true);

    public static string Fact(string subject, string attribute, string value, string? source = null)
    {
        if (!ValidSlot(subject) || !ValidSlot(attribute) || !ValidSlot(value))
            return Unavailable("欄位格式不符");
        var link = Link(source);
        if (source != null && link == null) return Unavailable("來源格式不符");
        return $"答案：{subject}的{attribute}是{value}。\n依據：{(link == null ? "未附外部佐證" : "可核對的查詢資料")}。\n來源：{link ?? "未提供"}";
    }

    // Reasons are application constants, not provider exception text or raw model output.
    public static string Unavailable(string reason, string? source = null)
    {
        var label = ValidSlot(reason) ? reason : "資料不足";
        return $"答案：目前無法確認。\n依據：{label}。\n來源：{Link(source) ?? "未提供"}";
    }

    public static string Transport(string mode, TransportQueryResponse? data, string? failure = null)
    {
        var records = data?.ResultTypeValue is TransportResultType.FinalAnswer or TransportResultType.RangeAnswer ? data.Records : null;
        var status = data?.ResultTypeValue switch
        {
            TransportResultType.NeedFollowUp when data.MissingFields.Contains("date") => "請補充日期",
            TransportResultType.NeedFollowUp when data.MissingFields.Contains("city") =>
                "我還需要確認所在城市，請補充城市名稱，例如台北市、新北市或桃園市",
            TransportResultType.RangeAnswer => "目前先依較寬條件整理，如果你要指定日期，請補充日期及時段",
            TransportResultType.NeedFollowUp => "請補充交通查詢條件",
            _ when records?.Count > 0 => "依交通資料回傳順序列出前三筆",
            _ => failure != null && ValidSlot(failure) ? failure : "沒有符合的班次"
        };
        string Row(int index)
        {
            var row = records?.ElementAtOrDefault(index);
            string Get(string key)
            {
                var value = row?.GetValueOrDefault(key)?.ToString();
                return value != null && ValidSlot(value) ? value : "未提供";
            }
            if (mode == "bus")
            {
                var arrival = int.TryParse(Get("estimate_minutes"), out var n) && n >= 0 ? $"{n} 分鐘" : "未提供";
                return $"路線 {Get("route_name")}，站名 {Get("stop_name")}，方向 {Get("direction")}，預估到站 {arrival}";
            }
            return $"班次 {Get(mode == "flight" ? "flight_no" : "train_no")}，出發 {Get("departure_time")}，抵達 {Get("arrival_time")}";
        }
        return $"答案：{status}。\n第 1 筆：{Row(0)}。\n第 2 筆：{Row(1)}。\n第 3 筆：{Row(2)}。\n來源：{(data == null ? "未提供" : "TDX")}";
    }

    private static string? Link(string? value) =>
        value is { Length: > 0 and <= 1500 } && !value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) &&
        Uri.TryCreate(value, UriKind.Absolute, out var url) && url.Scheme is "http" or "https" &&
        url.UserInfo.Length == 0 ? url.AbsoluteUri : null;
}
