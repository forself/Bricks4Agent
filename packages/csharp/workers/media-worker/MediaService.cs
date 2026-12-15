using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using WorkerSdk;

namespace MediaWorker;

public sealed class MediaHandler(string capability, MediaService service) : ICapabilityHandler
{
    public string CapabilityId => capability;
    public async Task<(bool Success, string? ResultPayload, string? Error)> ExecuteAsync(
        string requestId, string route, string payload, string scope, CancellationToken ct)
    {
        try {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new ArgumentException("Expected an object.");
            var args = root.TryGetProperty("args",out var a) && a.ValueKind==JsonValueKind.Object ? a :
                root.TryGetProperty("tool_args",out var b) && b.ValueKind==JsonValueKind.Object ? b : root;
            var result = capability == "media.generate" ? await service.Submit(args, ct) : await service.Status(args, ct);
            return (true, JsonSerializer.Serialize(result), null);
        } catch (ArgumentException ex) { return (false,null,ex.Message); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) {
            return (false,null,"Local media engine unavailable or rejected the workflow. Check ComfyUI models, queue and logs.");
        }
    }
}

public sealed class MediaService(HttpClient http, HttpClient? ollama = null,
    string reviewModel = MediaReviews.DefaultModel, string ffmpegPath = "ffmpeg", CancellationToken stopping = default)
{
    /// <summary>Pass as the second MediaService argument. Only typed media reviews can use this client.</summary>
    public static HttpClient CreateReviewPipeClient(string? pipeName = null) => new(new ReviewPipeHandler(pipeName)) {
        BaseAddress = ReviewPipeHandler.Address, Timeout = TimeSpan.FromMinutes(5.5),
        MaxResponseContentBufferSize = ReviewPipeHandler.MaxReplyBytes
    };

    static readonly Lazy<HttpClient> DefaultReview = new(() => CreateReviewPipeClient());
    readonly MediaReviews reviews = new(http, ollama ?? DefaultReview.Value, reviewModel, ffmpegPath, stopping);
    const int VideoFps = 24;
    static object Node(string type, object inputs) => new { class_type = type, inputs };
    static object[] Link(string id, int slot = 0) => [id, slot];
    public static (Dictionary<string,object> Graph, int Frames) Build(string prompt, string kind, int seconds, string prefix)
    {
        if (string.IsNullOrWhiteSpace(prompt) || prompt.Length > 2000) throw new ArgumentException("prompt must contain 1-2000 characters.");
        if (kind is not ("image" or "video")) throw new ArgumentException("kind must be image or video.");
        if (seconds is < 1 or > 10) throw new ArgumentException("seconds must be an integer from 1 to 10.");
        if(kind=="video"){
            int count=seconds*VideoFps;
            // H3 samples a 17k+5 AV latent; trim the decoded frames before encoding the silent clip.
            int latentFrames=5+17*((count-5+16)/17);
            return (new(){
                ["1"]=Node("UNETLoader",new {unet_name="minimax_h3_fl2va_pruned_int8_convrot.safetensors",weight_dtype="default"}),
                ["2"]=Node("CLIPLoader",new {clip_name="qwen3vl_32b_minimax_h3_int8_convrot.safetensors",type="minimax",device="default"}),
                ["3"]=Node("VAELoader",new {vae_name="minimax_h3_video_vae_fp16.safetensors"}),
                ["4"]=Node("MiniMaxH3ImageToVideo",new {clip=Link("2"),vae=Link("3"),prompt,width=384,height=256,length=latentFrames}),
                ["5"]=Node("LoraLoaderModelOnly",new {model=Link("1"),lora_name="minimax_h3_fl2v_turbo_8step_v1.0_comfyui_bf16.safetensors",strength_model=1.0}),
                ["6"]=Node("BasicGuider",new {model=Link("5"),conditioning=Link("4")}),
                ["7"]=Node("RandomNoise",new {noise_seed=Random.Shared.NextInt64(1,long.MaxValue)}),
                ["8"]=Node("SamplerCustomAdvanced",new {noise=Link("7"),guider=Link("6"),sampler=Link("11"),sigmas=Link("12"),latent_image=Link("4",1)}),
                ["9"]=Node("VAEDecode",new {samples=Link("8"),vae=Link("3")}),
                ["10"]=Node("SaveWEBM",new {images=Link("13"),filename_prefix=prefix,fps=VideoFps,codec="vp9",crf=32}),
                ["11"]=Node("KSamplerSelect",new {sampler_name="res_multistep"}),
                ["12"]=Node("BasicScheduler",new {model=Link("5"),scheduler="simple",steps=8,denoise=1.0}),
                ["13"]=Node("ImageFromBatch",new {image=Link("9"),batch_index=0,length=count})
            },count);
        }
        return (new() {
            ["1"]=Node("UNETLoader",new {unet_name="wan2.1_t2v_1.3B_fp16.safetensors",weight_dtype="default"}),
            ["2"]=Node("CLIPLoader",new {clip_name="umt5_xxl_fp8_e4m3fn_scaled.safetensors",type="wan",device="default"}),
            ["3"]=Node("VAELoader",new {vae_name="wan_2.1_vae.safetensors"}),
            ["4"]=Node("CLIPTextEncode",new {clip=Link("2"),text=prompt}),
            ["5"]=Node("CLIPTextEncode",new {clip=Link("2"),text="blurry, low quality"}),
            ["6"]=Node("EmptyHunyuanLatentVideo",new {width=640,height=384,length=1,batch_size=1}),
            ["7"]=Node("ModelSamplingSD3",new {model=Link("1"),shift=6.0}),
            ["8"]=Node("KSampler",new {model=Link("7"),positive=Link("4"),negative=Link("5"),latent_image=Link("6"),
                seed=Random.Shared.NextInt64(1,long.MaxValue),steps=20,cfg=6.0,sampler_name="uni_pc",scheduler="simple",denoise=1.0}),
            ["9"]=Node("VAEDecode",new {samples=Link("8"),vae=Link("3")}),
            ["10"]=Node("SaveImage",new {images=Link("9"),filename_prefix=prefix})
        }, 1);
    }
    public async Task<object> Submit(JsonElement args, CancellationToken ct)
    {
        var kind=args.GetProperty("kind").GetString() ?? "";
        int seconds=3;
        if (args.TryGetProperty("seconds",out var duration) && (kind!="video" || !duration.TryGetInt32(out seconds)))
            throw new ArgumentException("seconds is only supported for video and must be an integer.");
        var tag=Guid.NewGuid().ToString("N");
        var (graph,frames)=Build(args.GetProperty("prompt").GetString() ?? "",kind,seconds,"b4a/"+tag);
        var queue=await http.GetFromJsonAsync<JsonObject>("queue",ct);
        if (queue?["queue_pending"] is not JsonArray pending || pending.Count>=3)
            throw new ArgumentException("Local media queue is unavailable or full.");
        using var reply=await http.PostAsJsonAsync("prompt",new {prompt=graph},ct);
        reply.EnsureSuccessStatusCode();
        var result=await reply.Content.ReadFromJsonAsync<JsonObject>(ct);
        if (!Guid.TryParse(result?["prompt_id"]?.GetValue<string>(),out var id)) throw new InvalidDataException();
        return new {job_id=$"{id:N}.{tag}",status="queued",kind,frames,duration_seconds=kind=="video"?(double)frames/VideoFps:0};
    }
    public async Task<object> Status(JsonElement args,CancellationToken ct)
    {
        var parts=(args.GetProperty("job_id").GetString() ?? "").Split('.');
        if(parts.Length!=2 || !Guid.TryParseExact(parts[0],"N",out var id) || !Guid.TryParseExact(parts[1],"N",out var tag))
            throw new ArgumentException("Invalid media job ID.");
        if (reviews.TryGet((id, tag), out var cached)) return cached;
        var key=id.ToString();
        var history=await http.GetFromJsonAsync<JsonObject>("history/"+key,ct);
        if(history?[key] is not JsonObject job) {
            var q=await http.GetFromJsonAsync<JsonObject>("queue",ct);
            foreach(var (list,state) in new[]{("queue_running","running"),("queue_pending","queued")})
                if(q?[list] is JsonArray entries && entries.OfType<JsonArray>().Any(e=>e.Count>2 && e[1]?.ToString()==key &&
                    e[2]?["10"]?["inputs"]?["filename_prefix"]?.ToString()=="b4a/"+tag.ToString("N"))) return new {status=state};
            return new {status="unknown"};
        }
        var save=job["prompt"]?[2]?["10"];
        if(save?["inputs"]?["filename_prefix"]?.ToString()!="b4a/"+tag.ToString("N")) return new {status="unknown"};
        if(job["status"]?["status_str"]?.ToString()=="error") return new {status="failed"};
        if(job["status"]?["completed"]?.GetValue<bool>() == false) return new {status="running"};
        if(job["outputs"]?["10"] is JsonObject output)
            foreach(var list in output.Select(p=>p.Value).OfType<JsonArray>())
                foreach(var item in list.OfType<JsonObject>()) {
                    var file=item["filename"]?.ToString() ?? "";
                    if (item["subfolder"]?.ToString()!="b4a" || item["type"]?.ToString() is not (null or "output") ||
                        !file.StartsWith(tag.ToString("N")+"_",StringComparison.Ordinal) ||
                        !System.Text.RegularExpressions.Regex.IsMatch(file, @"\A[a-f0-9]{32}_[0-9]+_\.(png|webm)\z")) continue;
                    var video=file.EndsWith(".webm",StringComparison.Ordinal);
                    if (save?["class_type"]?.ToString() is string node && node!=(video?"SaveWEBM":"SaveImage"))
                        return MediaReviews.Failed;
                    return reviews.Start((id,tag), file, video, GenerationMilliseconds(job["status"]?["messages"] as JsonArray,key));
                }
        return new {status="failed"};
    }

    public static long? GenerationMilliseconds(JsonArray? events,string promptId){
        long? start=null;
        if(events==null)return null;
        foreach(var entry in events.OfType<JsonArray>()){
            if(entry.Count!=2 || entry[1] is not JsonObject meta || meta["prompt_id"]?.ToString()!=promptId ||
               meta["timestamp"] is not JsonValue value || !value.TryGetValue<long>(out var time) || time<0)continue;
            if(entry[0]?.ToString()=="execution_start")start=time;
            if(entry[0]?.ToString()=="execution_success" && start.HasValue && time>=start.Value)return time-start.Value;
        }
        return null;
    }
}
