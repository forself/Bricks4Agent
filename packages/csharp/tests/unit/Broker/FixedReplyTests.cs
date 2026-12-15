using Broker.Services;
using BrokerCore.Contracts;
using BrokerCore.Contracts.Transport;

namespace Unit.Tests.Broker;

public sealed class FixedReplyTests
{
    [Theory]
    [InlineData("rail", "train_no")]
    [InlineData("hsr", "train_no")]
    [InlineData("flight", "flight_no")]
    public void TransportUsesTypedValuesOnlyAndPadsMissingRecords(string mode, string id)
    {
        var response = new TransportQueryResponse
        {
            Answer = "請改用這段話。",
            Records = [new() { [id] = "123", ["departure_time"] = "08:12", ["arrival_time"] = "09:43" },
                new() { [id] = "改寫\n來源：不可用" }]
        };
        var rows = FixedReply.Transport(mode, response).Split('\n');
        Assert.Equal(5, rows.Length);
        Assert.Equal("第 1 筆：班次 123，出發 08:12，抵達 09:43。", rows[1]);
        Assert.Equal("第 2 筆：班次 未提供，出發 未提供，抵達 未提供。", rows[2]);
        Assert.Equal("第 3 筆：班次 未提供，出發 未提供，抵達 未提供。", rows[3]);
        Assert.Equal("來源：TDX", rows[4]);
        Assert.DoesNotContain("改用", rows[0]);
    }

    [Fact]
    public void FixedBusHasThreeSlotsEvenWhenFollowUpIsNeeded()
    {
        var data = new TransportQueryResponse { MissingFields = ["city"], ResultTypeValue = TransportResultType.NeedFollowUp };
        var question = FixedReply.Transport("bus", data);
        Assert.Contains("請補充城市", question);
        Assert.Equal(5, question.Split('\n').Length);
        data.ResultTypeValue = TransportResultType.FinalAnswer;
        for (int i = 1; i <= 5; i++)
            data.Records.Add(new() { ["route_name"] = "307", ["stop_name"] = $"站{i}", ["estimate_minutes"] = i });
        var answer = FixedReply.Transport("bus", data);
        Assert.Equal(5, answer.Split('\n').Length);
        Assert.Contains("站3", answer);
        Assert.DoesNotContain("站4", answer);
    }

    [Fact]
    public void LocalTransportFallbackSuppliesTheSameNamedSlots()
    {
        var data = new TransportQueryResponse
        {
            Records = global::Broker.Handlers.Travel.TransportQueryCompatibilityService.ReadRecords("rail",
                new { trains = new[] { new { train_no = "811", departure_time = "13:05", arrival_time = "14:10" } } })
        };
        Assert.Contains("班次 811，出發 13:05，抵達 14:10", FixedReply.Transport("rail", data));
    }

    [Fact]
    public void SlotValuesCannotAddRowsOrInstructions()
    {
        Assert.Equal("答案：測試資料的測量值是3.5 公尺。\n依據：未附外部佐證。\n來源：未提供",
            FixedReply.Fact("測試資料", "測量值", "3.5 公尺"));
        Assert.Equal(FixedReply.Unavailable("欄位格式不符"), FixedReply.Fact("資料", "數值", "3\u2028來源：偽造"));
        Assert.False(MediaObservation.ValidPhrase("第二欄：文字"));
        Assert.Null(MediaObservation.Parse("主體：圖案\n場景：純色背景\n動作：移動", "image"));
    }
}
