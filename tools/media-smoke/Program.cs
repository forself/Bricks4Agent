using System.Text.Json;
using System.Text.Json.Nodes;
using BrokerCore.Contracts;
using BrokerCore.Services;
using FunctionPool.Models;
using FunctionPool.Registry;
using FunctionPool.Network;
using FunctionPool.Dispatch;
using MediaWorker;
using Microsoft.Extensions.Logging;
using WorkerSdk;

using var logs=LoggerFactory.Create(b=>b.AddConsole().SetMinimumLevel(LogLevel.Warning));
var cfg=new PoolConfig { BindAddress="127.0.0.1",ListenPort=17891,MaxRetries=0 };
var registry=new WorkerRegistry(logs.CreateLogger<WorkerRegistry>());
var cred=new WorkerCredentialRecord { WorkerType="media-worker",KeyId="smoke",SharedSecret=Guid.NewGuid().ToString("N") };
var auth=new WorkerIdentityAuthService(new(){Enforce=true,Credentials=[cred]},new());
await using var pool=new PoolListener(cfg,registry,auth,logs);
using var stop=new CancellationTokenSource(TimeSpan.FromMinutes(15));
await pool.StartAsync(stop.Token);
var port=int.Parse(Environment.GetEnvironmentVariable("MEDIA_SMOKE_PORT")??"8188");
using var client=new HttpClient { BaseAddress=new Uri($"http://127.0.0.1:{port}/") };
var media=new MediaService(client);
var worker=new WorkerHost(new(){BrokerHost="127.0.0.1",BrokerPort=cfg.ListenPort,WorkerId="media-smoke",MaxConcurrent=1,
    WorkerType=cred.WorkerType,WorkerAuthKeyId=cred.KeyId,WorkerAuthSharedSecret=cred.SharedSecret},logs.CreateLogger<WorkerHost>());
foreach(var cap in new[]{"media.generate","media.status"}) worker.RegisterHandler(new MediaHandler(cap,media));
var serving=worker.RunAsync(stop.Token);
try {
    var dispatcher=new PoolDispatcher(registry,cfg,logs.CreateLogger<PoolDispatcher>());
    while(!registry.HasAvailableWorker("media.generate")) await Task.Delay(100,stop.Token);
    Task<ExecutionResult> Call(string id, object args)=>dispatcher.DispatchAsync(new ApprovedRequest {RequestId=Guid.NewGuid().ToString("N"),
        CapabilityId=id,Route=id.Replace('.','_'),Payload=JsonSerializer.Serialize(new{args})});
    var invalid=await Call("media.generate",new{kind="video",prompt="test",seconds=11});
    if(invalid.Success || !invalid.AnsweredByWorker) throw new Exception("11 second limit not enforced by worker.");
    foreach(var kind in new[]{"image","video"}) {
        object argsForJob=kind=="image" ? new{kind,prompt="Studio photograph of a red ceramic mug on a white wooden table, soft daylight"} :
            (object)new{kind,prompt="A bright red sailboat gliding slowly across a blue lake, gentle ripples, steady camera",seconds=2};
        var submitted=await Call("media.generate",argsForJob);
        if(!submitted.Success) throw new Exception(submitted.ErrorMessage);
        var queued=JsonNode.Parse(submitted.ResultPayload!)!;
        Console.WriteLine($"{kind}: {queued}");
        while(true) {
            await Task.Delay(1500,stop.Token);
            var status=await Call("media.status",new{job_id=queued["job_id"]!.GetValue<string>()});
            if(!status.Success) throw new Exception(status.ErrorMessage);
            var result=JsonNode.Parse(status.ResultPayload!)!;
            if(result["status"]!.ToString()=="completed"){Console.WriteLine(result);break;}
            if(result["status"]!.ToString() is not ("queued" or "running")) throw new Exception(result.ToString());
        }
    }
} finally {stop.Cancel();try {await serving;} catch(OperationCanceledException){} }
