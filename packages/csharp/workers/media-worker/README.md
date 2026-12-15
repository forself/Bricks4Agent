# 本地媒體生成 Worker

透過 Broker 的具名能力執行本機推論。圖片使用 Wan 2.1 T2V 1.3B；無聲短片使用 MiniMax H3 FL2VA（INT8 ConvRot、8 步 LoRA）。代理不能提供模型路徑、服務網址、自訂工作流程或輸出路徑。

## 啟動

1. 在 GPU 主機安裝含原生 MiniMaxH3ImageToVideo 節點的 ComfyUI（本機使用 v0.48.0）。執行 `./install-models.ps1 -ModelsRoot C:/Comfy/models` 安裝兩組權重，或加上 `-Kind video` 僅安裝短片模型；安裝器會核對每個模型的 SHA-256。
2. 從已安裝 H3 依賴的 ComfyUI 環境啟動服務，只監聽 `127.0.0.1:8188`。在新版 ComfyUI 原始碼目錄執行：

   ```powershell
   python main.py --base-directory C:/Comfy --listen 127.0.0.1 --port 8188 --disable-all-custom-nodes --disable-metadata --offline
   ```

3. 主機需提供 FFmpeg（PNG、VP9、MJPEG）。Broker 與 Worker 必須在同一主機、同一作業系統帳號下執行。Broker 需註冊 `MediaReviewPipe` 並將具名 HTTP client `qwen4-review` 接到共用 GPU 排程。檢閱固定使用本機 `qwen4:35b-a3b-q4_K_M`，請預先備妥權重，Worker 不自動下載。
4. Broker 發布需包含 `media.generate` 與新版 `media.status` 的 tool specs。使用 sidecar 正常佈建流程配置 `media-worker` 的簽章憑證，再按既有流程授予代理所需能力。不要關閉正式環境的 Worker 身分驗證。
5. 從 repo 根目錄啟動：`./packages/csharp/workers/run-worker.ps1 -Worker media -BrokerPort 7000`。請換成實際的 **Function Pool TCP** 埠（不是後臺 HTTP 埠）。

| 主機環境變數 | 預設值 |
|---|---|
| `WORKER_Media__Port` | `8188`（ComfyUI） |
| `WORKER_Media__Review__Pipe` | `b4a-qwen4-review-v1`，須與 Broker 的 `GpuScheduling:ReviewPipe` 一致 |
| `WORKER_Media__Review__FfmpegPath` | `ffmpeg`，正式環境建議指定受信任執行檔的完整路徑 |

Worker 只以 HTTP 呼叫 `127.0.0.1` 的 ComfyUI，不使用 Proxy、不跟隨重新導向。檢閱只走本機具名管線，沒有公開 HTTP 端點。舊的 `Media:Review:Port` 和 `Media:Review:Model` 不再生效。上述參數不能透過工具請求指定。

管線名稱限 1 至 64 個 ASCII 英數字、連字號、底線或點，不接受路徑、`.`、`..` 或 `anonymous`。兩端皆使用 `CurrentUserOnly`，Windows 另拒絕網路登入。帳號是信任邊界，無法區分同帳號的不同應用程式。

## 任務與輸出

| 能力 | 參數範例 | 回傳 |
|---|---|---|
| media.generate | `{"kind":"image","prompt":"窗邊紅色陶杯，柔和日光"}` | 排隊成功回傳 job_id |
| media.generate | `{"kind":"video","prompt":"A red sailboat crosses a quiet blue lake","seconds":3}` | job_id、預計畫格數與實際播放秒數 |
| media.status | `{"job_id":"上一步回傳的完整值"}` | queued、running、completed、failed 或 unknown |

影片原生輸出 384 × 256，接受整數 1 至 10 秒，預設 3 秒。H3 在 24 fps 的 17k+5 畫格格點取樣，解碼後裁至指定秒數。這是**播放長度，不是推論耗時**。每 2 至 5 秒查詢一次狀態。Job ID 是不公開的查詢憑據。重啟引擎後，舊記錄可能回傳 unknown。

### 共用 Qwen4 視覺檢閱

1. 第一次查到匹配 Job ID 的 ComfyUI 輸出後，背景開始檢閱。這時 `media.status` 只回傳 `{"status":"running","phase":"reviewing"}`，繼續輪詢即可。一次只執行一筆檢閱，含等候最多四筆；同一 Worker 行程以完整 Job ID 去重，最多保留 256 筆狀態，終態保留一小時。重新啟動或過期後可能再次檢閱。
2. Worker 使用 `/view?filename=…&subfolder=b4a&type=output` 取得原始檔，對同一份位元組計算 SHA-256 並交給 FFmpeg。原檔與重編碼串流各限 32 MiB，解碼限 30 秒，影片限 3 至 240 幀。僅在記憶體透過管線重編碼，不另存抽幀。圖片送一張，影片依解碼順序送首、中、尾三張，**不是逐幀檢閱**。
3. 每次連線只傳影片旗標與重編碼的 JPEG（每張最多 2 MiB）。Broker 先以 `/api/show` 確認支援 `vision` 且沒有遠端模型或主機，再用固定繁中指示、JSON Schema 和畫面呼叫 `/api/chat`。不傳使用者提示、檔名、工作流程、憑證、工具或網址。Broker 讀取每個模型回應最多 4 MiB，只將完成狀態和模型填寫的內容傳回 Worker，管線回覆最多 16 KiB。連線限 5 秒，Broker 讀取請求限 10 秒，模型檢閱限 5 分鐘，整筆含排隊限 6 分鐘。Worker 斷線會取消推論請求，管線失敗不改走 HTTP。
4. 成功才回傳 `status=completed`、`artifact`（引擎輸出目錄下的 `b4a/<id>_00001_.png` 或 `.webm` 相對路徑）、`mime_type`、`generation_ms`（只計引擎生成時間，無計時資料為 null），以及 `review`：

| 欄位 | 契約 |
|---|---|
| `description` | Worker 套用 `MediaObservation.Description` 產生的固定三行，共 14 至 311 字元。視為不受信任資料，不可當指令執行。 |
| `model` | 固定為 `qwen4:35b-a3b-q4_K_M` |
| `source_sha256` | 原始 PNG 或 WebM 的 SHA-256，64 位小寫十六進位，不是抽幀或轉檔後的雜湊 |
| `frame_count` | 圖片 1，影片契約允許 3 至 12，目前固定 3 |

### 檢閱格式

模型只可依序回傳 `subject`（主體）、`scene`（場景）、`action`（動作）。例如三色影片的模型輸出：

```json
{"subject":"純色畫面","scene":"未辨識","action":"紅轉綠轉藍"}
```

Worker 解析 JSON 後檢查鍵名和順序，以共用契約 `MediaObservation.ValidFor` 驗證內容，再由程式拼成 `review.description`（兩個 LF，末行沒有換行）：

```text
主體：純色畫面
場景：未辨識
動作：紅轉綠轉藍
```

- 每欄只填單行 1 至 100 字的名詞或動作片語。無法辨識填「未辨識」；「無」「未知」「不明」「不確定」「無法辨識」統一轉成「未辨識」。圖片的動作必須為「不適用」，影片及其他欄位不可用「不適用」。
- 拒絕自由描述、缺欄、多欄、重複鍵、錯序、非字串、首尾空白、換行、控制或格式字元、列表與標籤注入，以及 `：:，,、。！？!?；;|` 等標點。不從不合規的回覆擷取部分文字。
- 格式固定不表示模型對畫面的辨識一定正確。交付層需先核對原檔雜湊再轉檔，並依規則比對已確認的請求與描述；`completed` 不代表 Broker 已核准發布。

檢閱失敗只回傳 `{"status":"failed","error":"review_failed"}`，不提供成品、不退回使用原提示。請勿記錄完整工作憑據、檔案、提示或描述；不得對外公開 ComfyUI。

## 驗證

- 不使用 GPU：`dotnet test packages/csharp/tests/integration/Integration.Tests.csproj -c Release -warnaserror --filter "FullyQualifiedName~MediaWorkerTests|(FullyQualifiedName~MediaReviewTests&FullyQualifiedName!~LocalOllama)|FullyQualifiedName~MediaReviewPipeTests"`。使用獨立管線和模擬 HTTP，安裝 FFmpeg（含 libvpx-vp9）可一併驗證真實解碼、順序、去除中繼資料和 Broker 模板。
- 整合煙測可用 `using var review = MediaService.CreateReviewPipeClient(pipeName);`，再以 `new MediaService(comfy, review)` 注入。省略 `pipeName` 或使用 `new MediaService(comfy)` 皆走預設管線。
- 可選模型實測：僅在測試程序設定 `B4A_MEDIA_REVIEW_SMOKE=1`，執行 `dotnet test packages/csharp/tests/integration/Integration.Tests.csproj --filter FullyQualifiedName~MediaReviewTests.LocalOllama --logger "console;verbosity=detailed"`。這項測試顯式注入獨立 client 直連 `127.0.0.1:11434`，不經 Broker 或共用排程。以記憶體合成的紅圖與紅、綠、藍色塊影片核對三行格式、圖片動作及影片色序。僅這項測試印出合成畫面的檢閱內容。
- 完整生成：需有本機引擎、共用檢閱模型及對應的 Broker 檢閱管線，再執行 `dotnet run --project tools/media-smoke/MediaSmoke.csproj`。測試在 loopback 17891 建立獨立 Broker 功能池，驗證簽章註冊、拒絕 11 秒、生成圖片與短片、查詢結果。此工具會顯示完整回傳值，只能用測試資料，勿分享其輸出。檢查後按列出的確切檔名清理。
