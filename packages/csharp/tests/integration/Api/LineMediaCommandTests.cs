using Broker.Services;
using Xunit;

namespace Integration.Tests.Api;

public class LineMediaCommandTests
{
    [Theory]
    [InlineData(10000L,20456L,"10.46 秒")]
    [InlineData(null,20456L,"無計時資料")]
    [InlineData(30000L,20456L,"無計時資料")]
    public void DeliveryClock(long? start,long? end,string expected)=>
        Assert.Equal(expected,HighLevelLineNotification.FormatDeliveryTime(start,end));
    [Theory]
    [InlineData("/圖片 陶杯","image",3)]
    [InlineData("/video 10 red sailboat","video",10)]
    [InlineData("/影片 1秒 日出","video",1)]
    [InlineData("/街景VR 臺北府城北門","landmark",0)]
    [InlineData("/街廓合成","landmark",0)]
    [InlineData("/街廓合成 學勤路北商街廓","landmark",0)]
    public void Commands(string input,string kind,int seconds){
        var command=LineMediaCommand.Parse(input)!;
        Assert.Null(command.Error);Assert.Equal(kind,command.Kind);Assert.Equal(seconds,command.Seconds);
    }
    [Theory]
    [InlineData("/video 11 日出")]
    [InlineData("/video 0 日出")]
    [InlineData("/image ")]
    [InlineData("/街景VR ")]
    [InlineData("/街廓合成 其他場景")]
    [InlineData("/video lake")]
    public void RejectsMalformedRequests(string input)=>Assert.NotNull(LineMediaCommand.Parse(input)!.Error);
    [Fact] public void ConversationIsNotACommand()=>Assert.Null(LineMediaCommand.Parse("請解釋影片格式"));
    [Fact] public void BlockMenuUsesOnlyTheRegisteredScene(){
        var cmd=LineMediaCommand.Parse("/街廓合成")!;
        Assert.True(cmd.IsCampusBlock);Assert.Equal("學勤路北商街廓",cmd.Prompt);
        Assert.False(LineMediaCommand.Parse("/街景VR 北商大")!.IsCampusBlock);
    }
}
