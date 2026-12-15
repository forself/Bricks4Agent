# LINE GPU 併發測試量測

在 repo 根目錄用 Windows PowerShell 5.1 執行。先備妥含 `LineGpuConcurrencyTests` 的 Release 建置、本機測試用 ComfyUI、Ollama、審查環境、`$env:USERPROFILE\.dotnet\dotnet.exe` 與 PATH 上的 `nvidia-smi.exe`。以下指令會執行真實測試：

```powershell
& "$env:USERPROFILE\.dotnet\dotnet.exe" build packages/csharp/tests/integration/Integration.Tests.csproj -c Release -warnaserror
$run = Get-Date -Format 'yyyyMMdd-HHmmss-fff'
.\tools\media-smoke\measure-line-gpu.ps1 -OutputRoot 'D:\ComfyUI\output' -ReportDir "D:\gpu-runs\$run" -FfmpegPath 'C:\ffmpeg\bin\ffmpeg.exe' -TimeoutSeconds 1800
$LASTEXITCODE
```

請獨占這次測試使用的 GPU、Ollama 及 ComfyUI，勿與正式服務共用。預設 `-Scenario sailing` 生成「帆船，海面，航行」，可另用 `-Scenario flight` 生成「飛機，天空，飛行」，每次用新的報告目錄。測試子程序會根據此參數設定 `B4A_GPU_SCENARIO`。測試會實際載入／卸載模型、清空專用 ComfyUI 模型快取，刪除本次 WebM。測試用 Broker、具名管線及帳號與正式環境分開。程式內使用真實 Worker handler，不測 Function Pool TCP；LINE Worker 的送出請求以本機攔截取代手機收件。

讀取 `test.log` 時分開核對 `comfy.queue:overlap_verified` 和 `release`。實測允許兩種符合規則的發布決策：三欄達標時必須 `released` 並產生連結；有衝突或任一欄未達標必須 `review_rejected` 且不得有連結。推論失敗、缺少證據、未實際重疊或顯存位置錯誤都不通過。不要將測試退出碼 0 解讀成影片必定交付。

`-OutputRoot` 必須是 ComfyUI **既有的輸出根目錄**；`-ReportDir` 必須不存在。`-FfmpegPath` 省略時依序取 `B4A_MEDIA_FFMPEG`、PATH 上的 `ffmpeg.exe`，同目錄須有 `ffprobe.exe`。只有測試子程序覆寫 `B4A_GPU_LIVE=1`、`B4A_GPU_OUTPUT` 與 `B4A_MEDIA_FFMPEG`（兩個路徑均轉為絕對路徑）。執行器不建置、不還原套件，也不管理正式 LINE、憑證、模型或既有服務。

- `gpu.csv`：`timestamp_utc,phase,total_mib,used_mib,free_mib,gpu_util_pct`。UTC 範例：`2026-12-15T03:04:05.123Z`。測試前後各一筆（`before`、`after`），期間（`test`）每 500 ms 排程一次，查詢過慢時略過錯過的時點。
- `test.log`：`key=value` 統計、測試結果與 `B4A_GPU_LIVE {JSON}` 事件。事件保留 `utc_ms`（Unix 毫秒）、測試內 `elapsed_ms`、階段、狀態和白名單數值或布林欄位，不保存原始 stdout、stderr、識別碼、路徑或例外內容。
- 總計 `elapsed_ms` 含 dotnet 啟動及測試框架時間，不含前後採樣。`peak_used_mib`、`peak_gpu_util_pct` 僅計入 `test`；`peak_delta_mib` 為峰值減 `baseline_used_mib`。這是 GPU 0 **整張卡**的採樣值，其他負載也會計入，短暫尖峰可能漏測。

正常完成回傳 dotnet 結束碼。測試逾時回傳 `124`（預設 1800 秒）；執行器錯誤、沒有有效樣本或無法辨識通過的測試回傳 `125`。已有非零測試結束碼時優先保留。
