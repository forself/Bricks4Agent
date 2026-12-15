using MediaWorker;
using Xunit;

namespace Integration.Tests.Api;

public class MediaWorkerTests
{
    [Fact]
    public void EngineTimingUsesMatchingSuccessfulExecution(){
        var events=System.Text.Json.Nodes.JsonNode.Parse("""[["execution_start",{"prompt_id":"a","timestamp":2000}],["execution_success",{"prompt_id":"b","timestamp":2500}],["execution_cached",{"prompt_id":"a","timestamp":2600}],["execution_success",{"prompt_id":"a","timestamp":3134}]]""")!.AsArray();
        Assert.Equal(1134L,MediaService.GenerationMilliseconds(events,"a"));
        Assert.Null(MediaService.GenerationMilliseconds(events,"b"));
        Assert.Null(MediaService.GenerationMilliseconds(null,"a"));
    }
    [Fact]
    public void VideoNeverExceedsRequestedPlaybackDuration()
    {
        for (int seconds=1;seconds<=10;seconds++) {
            var (graph, frames)=MediaService.Build("wind on a lake","video",seconds,"b4a/test");
            Assert.Equal(seconds*24,frames);
            var nodes=System.Text.Json.JsonSerializer.SerializeToElement(graph);
            var inputs=nodes.GetProperty("4").GetProperty("inputs");
            Assert.Equal(384,inputs.GetProperty("width").GetInt32());
            Assert.Equal(256,inputs.GetProperty("height").GetInt32());
            var latent=inputs.GetProperty("length").GetInt32();
            Assert.Equal(5,latent%17);
            Assert.InRange(latent,frames,frames+16);
            Assert.Equal(frames,nodes.GetProperty("13").GetProperty("inputs").GetProperty("length").GetInt32());
        }
    }
    [Theory]
    [InlineData("video",11,"test")]
    [InlineData("video",0,"test")]
    [InlineData("audio",1,"test")]
    [InlineData("image",1," ")]
    public void InvalidGenerationIsRejected(string kind,int seconds,string prompt) =>
        Assert.Throws<ArgumentException>(()=>MediaService.Build(prompt,kind,seconds,"b4a/test"));
}
