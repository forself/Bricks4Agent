# Media Proposal Worker

獨立的 .NET 10 WorkerHost，只註冊 `media.propose`（route `media_propose`、runtime `media-proposal-worker`、`read / low / auto`）。[工具契約](../../broker/tool-specs/media.propose/tool.json)

這是規則式訪談，不需要模型、GPU、ComfyUI、LINE 憑證或產物目錄。每次只回一個問題或一份可編輯的提案。**`ready` 只表示已填齊欄位**，不是使用者確認、生成授權或驗收通過。版本、身分、確認、取消與後續派工由 Broker 處理。

## 啟動

在專案根目錄、已安裝 .NET 10 SDK 的 PowerShell 執行：

```powershell
dotnet --version
.\packages\csharp\workers\run-worker.ps1 -Worker media-proposal -BrokerHost localhost -BrokerPort 7000
```

若 SDK 只安裝在使用者目錄，先在該 PowerShell 執行 `$env:Path = "$env:USERPROFILE\.dotnet;$env:Path"`。啟動器依既有流程從 `worker-auth.json` 取得 **media-proposal-worker 自己的**身分並透過子程序環境交給 WorkerHost 簽署註冊。缺少身分時預設拒絕啟動。sidecar 的驗簽名單包含此身分，不會自動啟動這個 Worker；既有環境須由管理者依原流程佈建並讓 Broker 載入對應身分。

## 訪談契約

- 每輪重送原始 `brief`（1 至 2000 字，非全空白）、`kind`（`image` 或 `video`）與全部已回答或修改的欄位。影片每輪另帶整數 `seconds`（1 至 10）。圖片請省略 `seconds` 和 `action`。
- 先解析原始簡述，再用本輪的 `subject`、`scene`、`action` 逐欄覆寫。補充欄位各限 100 字、單行，不可含控制或格式字元。覆寫成空白或模糊詞時會再問該欄，不退回舊內容。
- 位置式：依「主體、場景、動作」順序寫兩或三段，可用中英文逗號、分號、直線或換行分隔。保留空欄位置，例如「紅色帆船，，向右航行」只問場景。圖片只用前兩欄。
- 標記式：主體／主角／subject、場景／背景／scene、動作／action 後接 `：`、`:` 或 `=`，順序不限。有標記時只按標記取值，衝突時追問。無結構的自由句不猜欄位，從未填的第一欄問起。
- `clarify` 僅回 `state, field, question`。將使用者答覆寫到 `field` 指定的欄位再重送。問題裡的例子不會自動採用，也不必儲存任何隱藏欄位。規則會排除常見空泛詞，不能理解所有自然語言，仍須讓使用者核對完整草案。
- WorkerHost 接受 `args`、相容格式 `tool_args` 或直接參數物件。型別錯誤、影片缺秒數、越界、補充欄換行等會回傳執行失敗與錯誤，不是訪談問題。

## 範例

以下每組依序是請求與結果。這兩輪可以分派到不同 Worker。

```json
{"route":"media_propose","args":{"kind":"video","brief":"紅色帆船，，向右航行","seconds":3}}
```

```json
{"state":"clarify","field":"scene","question":"要呈現的場景是什麼？例如「平靜湖面」。請回覆一個可見的場景。"}
```

```json
{"route":"media_propose","args":{"kind":"video","brief":"紅色帆船，，向右航行","seconds":3,"scene":"平靜湖面"}}
```

```json
{"state":"ready","subject":"紅色帆船","scene":"平靜湖面","action":"向右航行"}
```

若影片簡述已是「紅色帆船，平靜湖面，向右航行」，第一輪即可取得同一份提案。若只寫「療癒」，則先問主體，建議「白色紙船」搭配「清晨的荷花池」；只回答主體仍會追問場景，影片再問動作。

圖片使用標記並覆寫主體，不回傳動作：

```json
{"args":{"kind":"image","brief":"場景：清晨的荷花池；主體：白色紙船","subject":"藍色紙船"}}
```

```json
{"state":"ready","subject":"藍色紙船","scene":"清晨的荷花池"}
```

## 測試

```powershell
dotnet test packages/csharp/tests/integration/Integration.Tests.csproj -c Release --filter FullyQualifiedName~MediaProposalWorkerTests
node tools/agent/tests/test-agent-container-config.js
```

簽章測試使用臨時 loopback 連接埠、記憶體測試身分和既有驗簽器，經 WorkerHost 實際執行一輪請求，不需啟動正式 Broker 或接觸正式憑證。
