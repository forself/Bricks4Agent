using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using BrokerCore.Models;
using BrokerCore.Services;
using BrokerCore.Data;

namespace Broker.Services;

public sealed record LineMediaCommand(string Kind,string Prompt,int Seconds,string? Error=null)
{
    public const string CampusScene = "學勤路北商街廓";
    public bool IsCampusBlock => Kind=="landmark" && Prompt==CampusScene;
    public static LineMediaCommand? Parse(string text)
    {
        var parts=text.Trim().Split((char[]?)null,2,StringSplitOptions.RemoveEmptyEntries);
        if(parts.Length==0) return null;
        if(parts[0]=="/照片VR") return new("photo","單張照片 VR",0);
        if(parts[0]=="/街廓合成"){
            var scene=parts.ElementAtOrDefault(1)?.Trim();
            return new("landmark",CampusScene,0,scene is null or CampusScene ? null :
                "目前提供「學勤路北商街廓」：保留臺北大學正門，將北商校區移入學勤路。請輸入 /街廓合成。");
        }
        var kind=parts[0].ToLowerInvariant() switch { "/圖片" or "/image"=>"image","/影片" or "/video"=>"video","/街景vr" or "/地標vr" or "/lumiere"=>"landmark",_=>null };
        if(kind==null) return null;
        string prompt=parts.ElementAtOrDefault(1)?.Trim()??"";
        if(kind=="landmark")return new(kind,prompt,0,prompt.Length is <1 or >160 || prompt.Any(char.IsControl) ? "用法：/街景VR 臺北府城北門（地標或地址限 160 字）。" : null);
        int seconds=3;
        if(kind=="video"){
            var v=prompt.Split((char[]?)null,2,StringSplitOptions.RemoveEmptyEntries);
            if(v.Length!=2 || !int.TryParse(v[0].TrimEnd('秒'),out seconds) || seconds is <1 or >10)
                return new(kind,"",0,"用法：/影片 3 湖面上的紅色帆船。秒數須為 1 至 10 的整數。");
            prompt=v[1].Trim();
        }
        return new(kind,prompt,seconds,prompt.Length is <1 or >2000?"請輸入 1 至 2000 字的畫面描述。":null);
    }
}

public sealed partial class LineMediaJobs(IBrokerService broker, ISessionService sessions, ICapabilityCatalog caps,
    IRevocationService epochs, HighLevelLineWorkspaceService workspace, BrokerArtifactDownloadService links,
    IConfiguration config,BrokerDb db,ILogger<LineMediaJobs> log, ISemanticReleaseGate releaseGate) : BackgroundService
{
    private sealed record Job(string User,string Recipient,LineMediaCommand Command,byte[]? Photo,bool Preview,
        MediaProposal? Proposal = null, long? ConfirmedMs = null);
    private readonly Channel<Job> queue=Channel.CreateBounded<Job>(4);
    private readonly ConcurrentDictionary<string,byte> active=new();
    private readonly ConcurrentDictionary<string,(string User,string Recipient,TaskCompletionSource Consent)> sceneConfirmations=new();
    public bool Allowed(string user,string recipient) {
        var binding=db.Get<PortalUserCredential>(user);
        if(binding==null || binding.Disabled || binding.LineVerifiedAt==null || binding.LineUserId!=recipient) return false;
        var p=workspace.GetUserProfile(user);
        return config.GetValue<bool>("LineMedia:Enabled") && p!=null &&
            p.RegistrationStatus is not (HighLevelRegistrationStatus.Rejected or HighLevelRegistrationStatus.DeniedByPolicy);
    }
    public string ConfirmScene(string user,string recipient,string task) {
        if(!Allowed(user,recipient))return "找不到屬於你的待確認媒體任務。";
        if(sceneConfirmations.TryGetValue(task,out var scene)){
            if(scene.User!=user||scene.Recipient!=recipient)return "找不到屬於你的待確認媒體任務。";
            return scene.Consent.TrySetResult()?"已確認，正在生成 VR 場景。":"已確認，請等候交付。";
        }
        return "找不到屬於你的待確認媒體任務。";
    }
    public async Task<string> StartAsync(string user,string recipient,LineMediaCommand command,byte[]? photo=null,bool preview=false)
    {
        if (!Allowed(user,recipient)) return "正式媒體服務尚未啟用。";
        if (command.Kind is "image" or "video")
            return await StartProposalAsync(user, recipient, command);
        if (command.Kind is not ("photo" or "landmark")) return "不支援的媒體類型。";
        if(command.Kind=="photo" && (photo is not {Length: >=12 and <=614400} ||
            !(photo.AsSpan().StartsWith(new byte[]{255,216,255})||photo.AsSpan().StartsWith(new byte[]{137,80,78,71,13,10,26,10}))))
            return "請到常用請求點「拍照生成 VR」，再拍照或從相簿選圖。";
        if(!active.TryAdd(user,0)) return "你已有一筆媒體任務處理中。";
        if(queue.Writer.TryWrite(new(user,recipient,command,photo,preview))) return command.Kind=="photo"?(preview?"已收到 LINE 縮圖":"已收到照片")+"，照片 VR 已排隊，請點「確認派工」。":command.IsCampusBlock?"學勤路 × 北商校區合成已排隊，請稍候點「確認派工」。":"Lumiere 地標導覽已排隊，請點「確認派工」。完成後會把單頁 HTML 傳回這裡。";
        active.TryRemove(user,out _); return "媒體佇列已滿，請稍後再試。";
    }
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await foreach(var job in queue.Reader.ReadAllAsync(ct)){
            try {await Run(job,ct);}
            catch(OperationCanceledException) when(ct.IsCancellationRequested){return;}
            catch(Exception ex){
                log.LogError(ex,"LINE media job failed");
                workspace.QueueLineNotification(job.Recipient,"媒體未交付","請聯絡管理員檢查授權、工作站或下載入口。");
            }
            finally {active.TryRemove(job.User,out _);}
        }
    }
    private async Task Run(Job j,CancellationToken stop)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromMinutes(20));
        var ct=deadline.Token;
        var principal="line:"+j.User;
        void CheckPermission(){
            if(!Allowed(j.User,j.Recipient))
                throw new InvalidOperationException("Production permission unavailable.");
        }
        CheckPermission();
        bool photo=j.Command.Kind=="photo",landmark=photo||j.Command.Kind=="landmark";
        if (!landmark && (j.Proposal == null || j.Proposal.Prompt != j.Command.Prompt))
            throw new InvalidOperationException("Missing confirmed proposal.");
        var task=broker.CreateTask(principal,photo?"lumiere_photo_vr":landmark?"lumiere_landmark":"media_generation","{}",principal,"role_executor");
        var session=sessions.RegisterSession(task.TaskId,principal,"role_executor",Guid.NewGuid().ToString("N"),epochs.GetCurrentEpoch(),"");
        async Task<JsonNode> Call(string capability,object args,int seq,string? route=null){
            var req=await broker.SubmitExecutionRequestAsync(principal,task.TaskId,session.SessionId,capability,
                "LINE "+capability,JsonSerializer.Serialize(new {route=route??capability.Replace('.','_'),args}),seq.ToString(),task.TaskId);
            if(req.ExecutionState==ExecutionState.PendingApproval){
                var approval=broker.ListPendingApprovalsForApprover(principal,false).Single(x=>x.RequestId==req.RequestId);
                if (!landmark && capability != "media.generate")
                    throw new InvalidOperationException("Unexpected media approval.");
                CheckPermission();
                req = await broker.ApproveExecutionAsync(approval.ApprovalId,principal,landmark
                    ? "Owner confirmed the scoped street scene in bound LINE conversation"
                    : "Owner confirmed the exact media proposal in bound LINE conversation")
                    ?? throw new InvalidOperationException("Media approval was not accepted.");
                while(req.ExecutionState is ExecutionState.PendingApproval or ExecutionState.Allowed or ExecutionState.Dispatched){
                    await Task.Delay(3000,ct); CheckPermission();
                    req=broker.GetExecutionRequest(req.RequestId)??throw new InvalidOperationException("Missing request.");
                }
            }
            if(req.ExecutionState!=ExecutionState.Succeeded) throw new InvalidOperationException($"{capability}: {req.ExecutionState}: {req.PolicyReason}");
            return JsonNode.Parse(req.ResultPayload!)!;
        }
        try{
            if(landmark){
                {
                    var consent=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    sceneConfirmations[task.TaskId]=(j.User,j.Recipient,consent);
                    workspace.QueueLineNotification(j.Recipient,photo?"確認使用這張照片生成 VR？":j.Command.IsCampusBlock?"確認將北商校區移入學勤路街廓？":"確認生成地標 VR？",task.TaskId,"media_approval");
                    await consent.Task.WaitAsync(ct);CheckPermission();
                }
                var preset=photo?"lumiere-photo":"lumiere-landmark";
                const string capability="generation.scaffold.generate",route="generate_scaffold";
                await using var input=photo?await OpenPhotoInput(task.TaskId,j.Photo!,ct):null;
                var scope=new {routes=new[]{route},preset,landmark=j.Command.Prompt,photo_sha256=photo?System.Convert.ToHexString(SHA256.HashData(j.Photo!)):null,output_slot=task.TaskId,package_name="landmark",max_pages=1,package="definition-site-v1"};
                caps.CreateGrant(task.TaskId,session.SessionId,principal,capability,JsonSerializer.Serialize(scope),1,DateTime.UtcNow.AddMinutes(20));
                var result=await Call(capability,new {template=new {preset}},0,route);
                CheckPermission();await DeliverLandmark(j,task.TaskId,result,ct);
                return;
            }
            foreach(var (cap,quota) in new[]{("media.generate",1),("media.status",300)})
                caps.CreateGrant(task.TaskId,session.SessionId,principal,cap,JsonSerializer.Serialize(new {routes=new[]{cap.Replace('.','_')}}),quota,DateTime.UtcNow.AddMinutes(20));
            var args=new Dictionary<string,object>{{"prompt",j.Command.Prompt},{"kind",j.Command.Kind}};
            if(j.Command.Kind=="video") args["seconds"]=j.Command.Seconds;
            var job=(await Call("media.generate",args,0))["job_id"]!.GetValue<string>();
            if (!Regex.IsMatch(job, @"\A[a-f0-9]{32}\.[a-f0-9]{32}\z")) throw new InvalidDataException("Invalid media handle.");
            for(int seq=1;;seq++){
                await Task.Delay(5000,ct);CheckPermission();
                var status=await Call("media.status",new {job_id=job},seq);
                if(status["status"]?.ToString() is "queued" or "running") continue;
                if(status["status"]?.ToString()!="completed" && status["error"]?.ToString() != "review_failed")
                    throw new InvalidOperationException("Worker did not produce an artifact.");
                await DeliverMedia(j, task.TaskId, job[33..], status, ct);
                return;
            }
        } finally {sceneConfirmations.TryRemove(task.TaskId,out _);caps.RevokeSessionGrants(session.SessionId);sessions.CloseSession(session.SessionId,"LINE media finished");}
    }

    private async Task DeliverMedia(Job j, string task, string tag, JsonNode status, CancellationToken ct)
    {
        var video = j.Command.Kind == "video";
        var name = "media-" + Guid.NewGuid().ToString("N");
        var fileName = name + (video ? ".mp4" : ".jpg");
        var candidate = new ReleaseCandidate(task, j.Command.Kind, j.Command.Prompt, fileName,
            RequestedSeconds: video ? j.Command.Seconds : null, Proposal: j.Proposal);
        async Task RejectReview()
        {
            await releaseGate.CheckAsync(candidate, ct);
            workspace.QueueLineNotification(j.Recipient, "媒體未交付", "無法取得對應這份成品的獨立檢閱描述，未發布檔案。");
        }
        if (status["status"]?.ToString() != "completed" || status["review"] == null)
        {
            await RejectReview();
            return;
        }
        var rel = status["artifact"]?.ToString() ?? "";
        if (!rel.StartsWith("b4a/" + tag + "_", StringComparison.Ordinal) ||
            !Regex.IsMatch(rel,video ? @"\Ab4a/[a-f0-9]{32}_[0-9]+_\.webm\z" : @"\Ab4a/[a-f0-9]{32}_[0-9]+_\.png\z"))
            throw new InvalidDataException("Unexpected artifact reference.");
        var root = config["LineMedia:OutputRoot"] ?? throw new InvalidOperationException("No output root.");
        var file = new FileInfo(Path.Combine(root, rel));
        if (!file.Exists || file.Length is <= 0 or > 100_000_000 || file.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            file.Directory!.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("Invalid media artifact.");
        // A failed, cancelled or unverified conversion never appears in the user's documents.
        var staging = Directory.CreateTempSubdirectory("b4a-media-");
        try
        {
            var source = Path.Combine(staging.FullName, file.Name);
            file.CopyTo(source);
            await using var locked = File.OpenRead(source);
            var review = await MediaReview.BindAsync(j.Command.Kind, status["review"], locked, ct);
            if (review == null)
            {
                await RejectReview();
                return;
            }
            var preview = Path.Combine(staging.FullName, name + "-preview.jpg");
            var content = Path.Combine(staging.FullName, fileName);
            await Convert(source, preview, ["-frames:v","1","-vf","scale=320:-2","-q:v","5"], ct);
            await Convert(source, content, video
                ? ["-an","-vf","fps=12","-c:v","libx264","-pix_fmt","yuv420p","-movflags","+faststart"]
                : ["-frames:v","1","-q:v","2"], ct);
            var elapsed = status["generation_ms"]?.GetValue<long>();
            var summary = "生成耗時：" + (elapsed is >=0 ? FormattableString.Invariant($"{elapsed.Value/1000m:0.00} 秒") : "無計時資料");
            var measurements = video ? await VideoDetails(content, ct) : null;
            summary += "\n" + (measurements ?? "片長：不適用\n解析度：不適用");
            var verdict = await releaseGate.CheckAsync(candidate with
                { FilePath = content, Measurements = measurements, Review = review }, ct);
            if (!Allowed(j.User, j.Recipient)) throw new InvalidOperationException("LINE binding is no longer active.");
            if (!verdict.Allowed)
            {
                var reason = verdict.Code is "similarity_below_threshold" or "content_conflict"
                    ? "獨立檢閱描述與確認的提案不符，未發布檔案。"
                    : "產物未通過發布前檢核，請聯絡管理員核對。";
                workspace.QueueLineNotification(j.Recipient, "媒體未交付", reason);
                return;
            }
            var dest = workspace.GetManagedPaths(j.User)!.DocumentsRoot;
            string Sign(string path)
            {
                var published = Path.Combine(dest, Path.GetFileName(path));
                File.Move(path, published);
                var record = workspace.RecordArtifact(new() { UserId=j.User, Source="line_media", FileName=Path.GetFileName(path),
                    FilePath=published, DocumentsRoot=dest, RelatedTaskId=task, Success=true, OverallStatus="completed" });
                var url = links.CreateSignedDownloadUrl(record.ArtifactId);
                if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != "https")
                    throw new InvalidOperationException("No HTTPS delivery endpoint.");
                return u.AbsoluteUri;
            }
            workspace.QueueLineNotification(j.Recipient, video ? "短片已完成" : "圖片已完成", summary,
                j.Command.Kind, Sign(content), Sign(preview), j.ConfirmedMs);
            log.LogInformation("LINE media delivery queued for broker task {Task}", task);
        }
        finally { staging.Delete(recursive: true); }
    }
    private async Task<FileStream> OpenPhotoInput(string task,byte[] photo,CancellationToken ct){
        var root=config["Generation:OutputRoot"];
        if(root==null||!Path.IsPathFullyQualified(root)||!Regex.IsMatch(task,@"\Atask_[A-Za-z0-9_]+\z"))throw new InvalidDataException("Invalid photo slot.");
        var slot=Directory.CreateDirectory(Path.Combine(root,task));
        if(slot.Attributes.HasFlag(FileAttributes.ReparsePoint))throw new InvalidDataException("Invalid photo slot.");
        var stream=new FileStream(Path.Combine(slot.FullName,"photo.input"),FileMode.CreateNew,FileAccess.ReadWrite,FileShare.Read|FileShare.Delete,81920,FileOptions.DeleteOnClose);
        try{await stream.WriteAsync(photo,ct);await stream.FlushAsync(ct);return stream;}catch{await stream.DisposeAsync();throw;}
    }
    private async Task DeliverLandmark(Job job,string task,JsonNode result,CancellationToken ct){
        var root=config["Generation:OutputRoot"];
        var req=result["request_id"]?.GetValue<string>()??"";
        var relative=result["zip"]?["path"]?.GetValue<string>()??"";
        if(root==null||!Path.IsPathFullyQualified(root)||result["output_slot"]?.GetValue<string>()!=task||
           relative!=$"{task}/{req}/landmark-scaffold.zip"||
           !GenerationPackageIngestor.TryResolvePackage(root,task,req,relative,out var source,out _))
            throw new InvalidDataException("Invalid landmark package.");
        await using var input=File.OpenRead(source);
        if(input.Length>32*1024*1024||!string.Equals(System.Convert.ToHexString(await SHA256.HashDataAsync(input,ct)),result["zip"]?["sha256"]?.GetValue<string>(),StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Landmark package changed after ingest.");
        input.Position=0;using var zip=new ZipArchive(input,ZipArchiveMode.Read,true);
        var entry=zip.Entries.Single(e=>e.FullName=="site/index.html");
        const long maxHtmlBytes=64L*1024*1024;
        if(entry.Length<1 || entry.Length>maxHtmlBytes)throw new InvalidDataException("Invalid HTML size.");
        var dest=workspace.GetManagedPaths(job.User)?.DocumentsRoot??throw new IOException("No document root.");
        Directory.CreateDirectory(dest);
        bool photo=job.Command.Kind=="photo";
        var name=(photo?"photo-vr-":"lumiere-")+Guid.NewGuid().ToString("N")+(photo?".zip":".html");
        var target=Path.Combine(dest,name);
        var file=new FileStream(target,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        try{
            await using(file){
                await using var data=entry.Open();
                using var archive=photo?new ZipArchive(file,ZipArchiveMode.Create,true):null;
                using var page=archive?.CreateEntry("index.html",CompressionLevel.Fastest).Open();
                var output=page??file;
                var buffer=new byte[81920];long remaining=entry.Length;
                while(remaining>0){
                    int n=await data.ReadAsync(buffer.AsMemory(0,(int)Math.Min(buffer.Length,remaining)),ct);
                    if(n==0)throw new InvalidDataException("Truncated landmark HTML.");
                    await output.WriteAsync(buffer.AsMemory(0,n),ct);remaining-=n;
                }
                if(await data.ReadAsync(buffer.AsMemory(0,1),ct)!=0)throw new InvalidDataException("Oversized landmark HTML.");
            }
        }catch{File.Delete(target);throw;}
        var verdict = await releaseGate.CheckAsync(new ReleaseCandidate(task, photo ? "photo_vr" : "landmark_vr",
            job.Command.Prompt, name, FilePath: target), ct);
        if(!Allowed(job.User,job.Recipient))throw new InvalidOperationException("LINE binding is no longer active.");
        if (!verdict.Allowed)
        {
            File.Delete(target);
            workspace.QueueLineNotification(job.Recipient, "VR 未交付", "產物未通過發布前語意檢核，請聯絡管理員核對。");
            return;
        }
        var record=workspace.RecordArtifact(new(){UserId=job.User,Source="line_landmark",FileName=name,FilePath=target,DocumentsRoot=dest,RelatedTaskId=task,Success=true,OverallStatus="completed"});
        var signed=links.CreateSignedDownloadUrl(record.ArtifactId);
        if(!Uri.TryCreate(signed,UriKind.Absolute,out var url)||url.Scheme!="https")throw new InvalidOperationException("No HTTPS delivery endpoint.");
        var download=Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(url.AbsoluteUri,"openExternalBrowser","1");
        if(photo){
            var expiry=Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(url.Query)["exp"];
            var deadline=long.TryParse(expiry,out var sec)?DateTimeOffset.FromUnixTimeSeconds(sec).ToOffset(TimeSpan.FromHours(8)).ToString("MM/dd HH:mm"):"";
            workspace.QueueLineNotification(job.Recipient,"照片 VR 已完成",(job.Preview?"使用 LINE 縮圖。":"使用你傳送的照片。")+"下載 ZIP，解壓縮後開啟 index.html，即可離線走動、查看及編輯立體場景。尺寸、背面與未拍區域為推估，並非現場掃描。\n連結有效至 "+deadline+"（台灣時間）。\n"+download);
        }
        else if(job.Command.IsCampusBlock)
            workspace.QueueLineNotification(job.Recipient,"街廓合成已完成","學勤路 × 北商校區（虛構合成）\n點連結用瀏覽器下載 HTML，儲存後可離線走動與編輯。\n"+download);
        else
            workspace.QueueLineNotification(job.Recipient,"Lumiere 地標 VR 已完成",job.Command.Prompt+"\n點連結用瀏覽器下載 HTML，儲存後可離線走動與編輯。在「模型來源」可核對街景覆蓋情形。\n"+download);
        log.LogInformation("LINE landmark delivery queued for broker task {Task}",task);
    }
    private async Task<string> VideoDetails(string path,CancellationToken ct){
        var ff=config["LineMedia:Ffmpeg"]!;
        var probe=Path.Combine(Path.GetDirectoryName(ff)!,"ffprobe"+Path.GetExtension(ff));
        var psi=new ProcessStartInfo(probe){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true};
        foreach(var arg in new[]{"-v","error","-select_streams","v:0","-show_entries","stream=width,height:format=duration","-of","json",path})psi.ArgumentList.Add(arg);
        try{
            using var process=Process.Start(psi)??throw new IOException("ffprobe did not start");
            string output;
            try{output=await process.StandardOutput.ReadToEndAsync(ct);await process.WaitForExitAsync(ct);}
            catch(OperationCanceledException){if(!process.HasExited)process.Kill(true);throw;}
            if(process.ExitCode!=0)throw new IOException("ffprobe failed");
            using var doc=JsonDocument.Parse(output);
            var stream=doc.RootElement.GetProperty("streams")[0];
            var duration=decimal.Parse(doc.RootElement.GetProperty("format").GetProperty("duration").GetString()!,System.Globalization.CultureInfo.InvariantCulture);
            return FormattableString.Invariant($"片長：{duration:0.###} 秒\n解析度：{stream.GetProperty("width").GetInt32()} × {stream.GetProperty("height").GetInt32()}");
        }catch(Exception ex) when(ex is not OperationCanceledException){
            log.LogWarning(ex,"Could not read LINE video metadata");return "片長與解析度：無法讀取";
        }
    }
    private async Task Convert(string input,string output,string[] options,CancellationToken ct){
        var ff=config["LineMedia:Ffmpeg"];
        if(string.IsNullOrEmpty(ff)||!Path.IsPathFullyQualified(ff)) throw new InvalidOperationException("Configure an absolute ffmpeg executable.");
        var psi=new ProcessStartInfo(ff){UseShellExecute=false,CreateNoWindow=true};
        foreach(var arg in new[]{"-nostdin","-loglevel","error","-n","-i",input}.Concat(options).Append(output))psi.ArgumentList.Add(arg);
        using var p=Process.Start(psi)??throw new InvalidOperationException("ffmpeg did not start.");
        try{await p.WaitForExitAsync(ct);}catch(OperationCanceledException){if(!p.HasExited)p.Kill(true);throw;}
        if(p.ExitCode!=0)throw new InvalidDataException("Media conversion failed.");
    }
}
