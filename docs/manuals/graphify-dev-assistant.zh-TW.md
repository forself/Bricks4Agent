# Graphify 開發輔助使用手冊

Date: 2026-07-02
Status: developer-assistant pilot, not runtime service
Reviewed: 2026-07-02 against `package.json` Graphify scripts and `tools/scripts/graphify-dev.mjs`

## 1. 定位

Graphify 目前只作為 Bricks4Agent 的開發輔助工具，用來快速定位大型 codebase 的 symbol、來源檔、相依節點與粗略結構關係。

它不是正式 RAG、不是 broker capability、不是 FunctionPool worker，也不是使用者-facing 知識庫服務。

目前採用模式：

- 使用 workspace-local Python venv：`.run/graphify-venv`
- 輸出 code-only graph：`.run/graphify/bricks4agent-code/graphify-out/graph.json`
- 固定使用 `graphify update . --no-cluster`
- 不安裝 Graphify hooks
- 不修改 `AGENTS.md`
- 不使用 `graphify extract` 作為日常命令

## 2. 為什麼不用 extract

`graphify extract . --no-cluster` 仍可能進入 semantic extraction。若環境中存在 Claude/OpenAI/Gemini 等 provider key，Graphify 可能自動選擇該 backend；若套件或 key 不完整，會失敗；若完整，則可能把 corpus 送到 provider。

Bricks4Agent 目前的開發輔助模式只需要 AST/code graph，因此使用 `update . --no-cluster`。

## 3. 安裝

```powershell
npm run graphify:bootstrap
```

這會：

1. 建立 `.run/graphify-venv`。
2. 安裝 pinned package：`graphifyy==0.9.4`。

`.run/` 已在 `.gitignore`，不會進入版本控制。

## 4. 建立或更新 code graph

```powershell
npm run graphify:update
```

目前 pilot 實測結果：

```text
16629 nodes
32502 edges
graph.json 約 21 MB
```

實際數字會隨 repo 變更而改變。

## 5. 查詢方式

查 symbol：

```powershell
npm run graphify:explain -- HighLevelAtomicTaskChainGate
npm run graphify:explain -- PoolDispatcher
npm run graphify:explain -- RagRetrieveHandler
```

問自然語言問題：

```powershell
npm run graphify:query -- "Where is FunctionPool worker fallback dispatch configured?"
```

查兩個 symbol 的粗略路徑：

```powershell
npm run graphify:path -- InProcessDispatcher DocumentArtifactGenerateHandler
```

檢查本機狀態：

```powershell
npm run graphify:doctor
```

## 6. 使用準則

Graphify 結果只能作為「定位輔助」，不能直接作為架構事實。回答或修改前仍需讀原始碼與文件。

比較可靠：

- `explain <exact symbol>`
- 找 class / handler / service / interface 的來源檔與相依節點
- 大型改動前快速找可能受影響的區域

目前不可靠或需要人工驗證：

- 自然語言 query 的起點選擇
- `path` 結果經過 common import hub 時的實際意義
- runtime route、DI 註冊、permission gate 的真實執行順序
- 文件語意與設計意圖，因目前沒有跑 semantic extraction

## 7. 與既有架構的關係

Graphify 不改變 Bricks4Agent runtime：

- 不接 broker。
- 不建立 tool-spec。
- 不建立 worker。
- 不進入 atomic task-chain。
- 不取代 `SharedContextEntry` / RAG retrieval core。
- 不進入使用者 portal 或 LINE 流程。

後續若要 worker 化，應另行設計 `knowledge.project_graph.*` capability，並先處理版本 pinning、輸出隔離、provider 禁用、audit 與 artifact 交付邊界。
