using System.Net;
using System.Reflection;
using System.Text.Json;
using LineWorker;
using Microsoft.Extensions.Logging.Abstractions;

namespace Unit.Tests.Workers.LineWorker;

public class LinePhotoVrTests
{
    sealed class Handler(Func<HttpRequestMessage,Task<HttpResponseMessage>> send):HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken ct)=>send(r);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CameraOptInUsesOnlyTheSameDirectChatAndOneImage(bool oversized)
    {
        var reads=new List<string>();var cards=new List<string>();var brokerBodies=new List<string>();
        byte[] jpeg=[255,216,255,0,0,0,0,0,0,0,0,0];
        using var api=new LineApiClient("test","test",new Handler(async req=>{
            if(req.Method==HttpMethod.Get){
                var path=req.RequestUri!.AbsolutePath;reads.Add(path);
                return new(HttpStatusCode.OK){Content=new ByteArrayContent(oversized&&!path.EndsWith("/preview")?new byte[614401]:jpeg)};
            }
            cards.Add(await req.Content!.ReadAsStringAsync());return new(HttpStatusCode.OK){Content=new StringContent("{}")};
        }));
        var broker=new Handler(async r=>{
            brokerBodies.Add(await r.Content!.ReadAsStringAsync());
            return new(HttpStatusCode.OK){Content=new StringContent("""{"data":{"reply":"ok"}}""")};
        });
        var temp=Directory.CreateTempSubdirectory();
        try{
            using var receiver=new WebhookReceiver(43211,"localhost",api,temp.FullName,"http://localhost",NullLogger.Instance);
            var dispatcher=new InboundDispatcher(receiver,api,"not-on-list","https://broker.test",NullLogger.Instance,brokerHandler:broker);
            async Task Event(string owner,string origin,string type,string text=""){
                string raw=JsonSerializer.Serialize(new {events=new[]{new {type=type=="postback"?"postback":"message",source=new {type=origin,userId=owner},
                    postback=new {data=text},message=new {type,id="123456",text,contentProvider=new {type="line"}}}}});
                var parse=typeof(WebhookReceiver).GetMethod("ParseAndEnqueue",BindingFlags.NonPublic|BindingFlags.Instance)!;
                await (Task)parse.Invoke(receiver,[raw,CancellationToken.None])!;
                var process=typeof(InboundDispatcher).GetMethod("ProcessMessage",BindingFlags.NonPublic|BindingFlags.Instance)!;
                while(receiver.InboundQueue.TryDequeue(out var m))await (Task)process.Invoke(dispatcher,[m,CancellationToken.None])!;
            }
            await Event("A","user","text","拍照生成 VR");
            Assert.Contains("\"cameraRoll\"",cards.Last());Assert.Contains("\"camera\"",cards.Last());
            await Event("B","user","image");await Event("A","group","image");
            using var card=JsonDocument.Parse(cards.Last());
            var token=card.RootElement.GetProperty("messages")[0].GetProperty("contents").GetProperty("body").GetProperty("contents")[1].GetProperty("action").GetProperty("data").GetString()!;
            await Event("A","user","postback",token);
            Assert.Empty(reads);Assert.Empty(brokerBodies);
            await Event("A","user","image");await Event("A","user","image");
            Assert.Equal(oversized?2:1,reads.Count);Assert.Equal("/v2/bot/message/123456/content",reads[0]);
            if(oversized)Assert.EndsWith("/content/preview",reads[1]);
            using var doc=JsonDocument.Parse(Assert.Single(brokerBodies));var msg=doc.RootElement;
            Assert.Equal("A",msg.GetProperty("user_id").GetString());Assert.Equal("/照片VR",msg.GetProperty("message").GetString());
            Assert.Equal(jpeg,msg.GetProperty("photo").GetBytesFromBase64());Assert.Equal(oversized,msg.GetProperty("preview").GetBoolean());
            await Event("B","user","postback",token);await Event("B","user","postback",token);
            Assert.Equal(2,brokerBodies.Count);
            using var own=JsonDocument.Parse(brokerBodies[1]);Assert.Equal("B",own.RootElement.GetProperty("user_id").GetString());
        }finally{temp.Delete(true);}
    }
}
