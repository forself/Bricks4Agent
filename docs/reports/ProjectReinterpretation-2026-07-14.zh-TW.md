# Bricks4Agent 專案重新解讀

日期：2026-07-14

性質：依目前儲存庫實作重新建立的專案全貌，不取代個別設計文件與操作手冊

## 一句話定義

Bricks4Agent 是一個 **以 Broker 為唯一治理中樞，把自然語言意圖轉成可驗證、可授權、可審批、可追蹤之結構化工作，再交由受控執行節點完成的 AI 作業平台**。

它不是單一聊天機器人、單一 Agent CLI、LINE Bot、網站產生器或 Worker 集合。這些都是入口、推理節點、執行能力或交付工具；真正把專案串起來的是 Broker 所維持的治理邊界。

## 1. 重新解讀後的核心命題

這個專案真正要解決的不是「如何讓模型做更多事」，而是：

> 當人或模型要求系統採取行動時，如何把模糊語言收斂成有限、可檢查的能力呼叫，並確保每一步都受身分、範圍、政策、審批、配額與稽核約束。

因此，系統的主軸可分成五層：

1. **通道層**：接收 LINE、管理介面、Portal、Agent 或 API 請求。
2. **理解層**：分辨對話、查詢與 production 工作，建立草稿、記憶、執行意圖與專案訪談狀態。
3. **結構化治理層**：把可執行意圖編譯成 task、plan、atomic task chain、capability 與具體 payload。
4. **決策層**：依 session、principal、role、grant、scope、schema、risk 與 approval policy 決定允許、拒絕或等待審批。
5. **執行與證據層**：由 Worker、受信任 Adapter 或 Broker 內部 handler 執行，保存結果、驗證紀錄、稽核軌跡與可交付產物。

換句話說，模型負責提出與解釋，Broker 負責裁決與記錄，執行節點只消費結構化意圖。

## 2. 系統全貌

```text
使用者 / 操作者 / 受控 Agent
        │
        ├─ LINE webhook → line-worker ───────────────┐
        ├─ user portal / local admin ────────────────┤
        ├─ governed agent CLI / container ───────────┤
        └─ HTTP API ─────────────────────────────────┘
                              │
                              ▼
                    Broker / High-Level Coordinator
          ┌───────────────────┼────────────────────┐
          │ 語意路由與記憶     │ Task / Plan / Atomic Chain │
          │ 使用者與工作區     │ Capability / Grant / Scope │
          │ LLM Proxy / RAG    │ Policy / Approval / Audit  │
          └───────────────────┼────────────────────┘
                              │ 僅傳遞核准後的結構化請求
            ┌─────────────────┼───────────────────┐
            ▼                 ▼                   ▼
      Broker 內部 Handler    Function Pool Worker   Trusted Adapter
      產物生成、查詢等       檔案/瀏覽器/爬蟲/TDX   repo patch/build-test
            │                 │                   │
            └─────────────────┼───────────────────┘
                              ▼
                SQLite 文件狀態 / 產物 / 驗證 / Audit
                              │
                              ▼
                    LINE、Portal、下載或外部交付
```

### 2.1 Canonical 路徑

目前正式的 LINE 路徑是：

```text
LINE webhook → ngrok public URL → line-worker
→ broker /api/v1/high-level/line/process
→ high-level coordinator
```

`tools/agent --line-listen` 仍存在，但定位是 legacy/development-only，不應被解讀成正式架構。

### 2.2 Broker 是控制平面，不是自主規劃者

Broker 並不應自行憑空決定業務目標。高階模型或規則提出 interpretation、draft、proposition 與 plan；Broker 驗證這些結構是否合法、是否在授權範圍內、是否需人工審批，並把決策與執行結果持久化。

這個區分非常重要：系統的可信度不是建立在「模型不犯錯」，而是建立在「模型的提案在執行前必須穿過可重現的治理程序」。

## 3. 一個請求如何流動

### 3.1 入口與身分

LINE 使用者先經 line-worker 進入 Broker；Worker 本身以 worker type、key id 與 shared secret 驗證。管理介面有 local-admin session 與操作員權限；使用者 Portal 則可透過 LINE 驗證與短效連結建立使用者側身分。受控 Agent 透過 session registration、scoped token、principal、role 與 task context 進入。

身分不是 UI 裝飾，而是後續 scope、grant、approval tier 與 audit attribution 的根。

### 3.2 高階路由

`HighLevelCoordinator` 將輸入放入三種主要語境：

- **Conversation**：一般對話與延續互動。
- **Query**：搜尋、交通、關聯查詢等可由受控工具回答的需求。
- **Production**：會建立文件、程式、系統骨架、網站重建等產物的工作。

Coordinator 同時維護使用者 profile、conversation、draft、memory、interpretation、execution intent 與 project interview 狀態。Production 不應由一句模糊指令直接落地；它會先形成草稿、要求必要資訊、確認或取消，再進入正式執行邊界。

### 3.3 從意圖到原子任務鏈

目前 `doc_gen`、`code_gen`、`system_scaffold`、`site_rebuild` 四類 production 工作，會在 task/plan/handoff 持久化與執行前進入 atomic task-chain gate。

其核心轉換是：

```text
自然語言需求
→ production draft
→ proposition（命題）
→ subject / behavior / object
→ 白名單 capability route
→ AtomicTaskStep
→ PlanNode + 結構化 payload
→ pre-dispatch verification
→ materialize task / plan / chain
```

Atomic chain 的意義不是把大工作切得越碎越好，而是建立一個 Broker 能明確回答的邊界：這一步想對什麼對象做什麼、使用哪個 capability、payload 是否符合契約、是否通過驗證，以及後續結果可否對應回原始命題。

目前 compiler 對上述四類工作各形成一個原子步驟；因此它是已落地的第一階段治理骨架，尚不是能任意分解所有工作類型的通用規劃器。

### 3.4 政策裁決與審批

Execution request 不是到達 Broker 就等於可執行。Broker 會逐層確認：

- session 與 token 是否有效；
- capability 是否存在且 tool spec 可用；
- task/session 是否有有效 grant；
- quota 與期限是否仍有效；
- payload schema、route 與 path scope 是否匹配；
- risk 與 approval policy 應回傳 `Allow`、`Deny` 或 `RequireApproval`。

`RequireApproval` 會保存待決 request 並建立 approval record，而不是先做再補簽。User tier 由工作擁有者在自己的範圍內決定；Admin tier 處理全域或升權操作。Critical/dual-approval 路徑要求不同 approver，核准時也會重新檢查 capability 與 grant，避免使用過期授權執行舊請求。

### 3.5 派送、驗證與回傳

通過裁決後，請求才會由 dispatcher 送往：

- Broker 內部 route handler；
- Function Pool 中的專用 Worker；
- execution-adapter-worker 這類受信任執行節點。

結果回到 Broker 後，會與 execution request、task、plan、atomic chain、verification record、shared context 或 artifact 關聯，再透過 LINE、下載端點、Portal 或外部交付服務回到使用者。

## 4. 主要程式區域與責任

### 4.1 `packages/csharp/broker-core`

這是治理領域核心，包含資料模型、契約與不依賴 UI 的服務：

- session、task、plan、execution request；
- capability catalog、grant、policy engine、approval；
- shared context 與 audit；
- atomic task chain、step、verification、materializer 與 execution session；
- BrokerService 的核准、擱置、拒絕與派送生命週期；
- SQLite 初始化與 BaseOrm 映射。

如果要判斷「系統真正允許什麼」，應優先閱讀這裡，而不是從前端按鈕或聊天回覆推論。

### 4.2 `packages/csharp/broker`

這是 ASP.NET Core 控制平面主機與整合層：

- `Program.cs` 組裝資料庫、加密、token、cache、LLM proxy、RAG、Function Pool、各種服務與 endpoints；
- `HighLevelCoordinator` 負責 LINE 高階互動、production draft、專案訪談與交付協調；
- `Endpoints/` 提供 session、task、plan、execution、approval、audit、context、runtime、worker、browser、deployment、portal、local-admin 與 atomic-chain API；
- `Handlers/Artifact/` 把原子 capability route 接回文件、程式、系統骨架與網站重建能力；
- `Services/Atomic/` 實作命題分解、ontology、LLM verifier、gate 與 response composition；
- `line-admin.html` 與使用者頁面是現有操作表面，不代表另有一套旁路治理。

Broker 可依設定啟用 in-process dispatcher 或 Function Pool；這是部署選擇，不應改變治理語意。

### 4.3 Worker 與 Adapter

目前 C# 執行節點各有清楚邊界：

- **line-worker**：LINE ingress/egress bridge；正式路徑只把工作交給 Broker high-level coordinator。
- **file-worker**：受控檔案能力。
- **browser-worker**：以 Playwright 實作瀏覽器抓取/動作能力，搭配 site binding、user grant、system binding 與 lease。
- **site-crawler-worker**：網站擷取、結構分析、模板匹配、重建與封裝；也支援 broker-free reconstruction CLI 作為工具路徑。
- **transport-tdx-worker**：交通資料能力，實際 live 驗證受 TDX credentials 影響。
- **execution-adapter-worker**：執行 `repo.patch.apply` 與 `build.test.run` 等高風險但受約束的真實工作；它是 Broker 可派送的受信任節點，不是 Agent 可直接呼叫的 shell。

Worker SDK 與 Function Pool 提供註冊、心跳、能力路由與 dispatch 的共同機制。Worker 不負責決定使用者是否有權執行；它只執行 Broker 已核准的結構化要求，並仍需在自己的邊界做輸入與路徑防護。

### 4.4 `tools/agent`

Node.js Agent CLI 同時保留三種用途：

- direct provider 的本機實驗模式；
- CRUD / `project.json` 產生 pipeline；
- governed mode。

正式治理觀點應以 governed mode 為準：Agent 的工具請求與 LLM 流量都經 Broker，容器不持有正式 provider 執行權。容器版本再加上 non-root、read-only rootfs、capability drop、no-new-privileges、內部網路與受控 workspace 等隔離。

這表示 Agent 是「提出下一步的受限推理迴圈」，不是系統最高權限主體。

### 4.5 產生器、模板與元件庫

`tools/spa-generator`、`templates/spa` 與 `packages/javascript/browser` 構成另一條重要產品線：

- definition template 描述頁面、資料、操作與後端能力；
- generator 將結構化定義 materialize 成 vanilla JS SPA 與 .NET 10.0/BaseOrm backend；
- runtime renderer、page builder、definition editor 與 schema 支援可視化或資料驅動生成；
- JavaScript component library 是生成結果的 canonical UI 元件表面；
- site-crawler 的重建輸出透過明確 binding 對齊該元件集合。

這組能力不是與 Broker 無關的附屬 demo。它是 production 工作可以產出的「系統與網站實體」，只是產生器本身仍能獨立開發、測試與使用。

### 4.6 資料、快取、日誌與 RAG

- **BaseOrm + SQLite**：主要控制平面狀態；shared context 採文件式記錄，atomic chain 等治理資料亦持久化於此。
- **cache-server / cache-client / cache-protocol**：可選的分散式 cache 與 fallback；未啟用時核心流程仍可使用資料庫實作。
- **BaseLogger**：跨服務的治理式記錄基礎。
- **rag-service 與 Broker RAG services**：匯入、切分、embedding、檢索與查詢能力；RAG 是提供證據的服務，不取代 capability/policy 邊界。
- **LLM Proxy**：統一 Ollama、OpenAI-compatible/Responses 與 Anthropic 等模型流量，使受控 Agent 不必直接持有 provider 憑證。

## 5. 工作區與資料所有權

使用者資料的 canonical workspace 為：

```text
{AccessRoot}/{channel}/{userId}/{conversations|documents|projects}
```

這個目錄規則同時是資料隔離與政策判定的一部分。`scope.paths`、`scope.routes` 與使用者所有權共同決定工作是否可自動執行、需要升權審批，或必須拒絕。不能把 workspace root 只當成方便整理檔案的設定值。

## 6. 對外表面

Broker 的 API 大致分為以下家族：

| 表面 | 用途 |
| --- | --- |
| `/api/v1/high-level/*` | LINE 高階處理、使用者設定、草稿與通知 |
| `/api/v1/sessions/*` | Agent/session 註冊、心跳、關閉與 token 生命週期 |
| `/api/v1/tasks/*`, `/plans/*` | 工作與 DAG plan 建立、驗證、提交及狀態 |
| `/api/v1/atomic-task-chains/*` | 原子任務鏈查詢與治理可觀測性 |
| `/api/v1/execution-requests/*` | 結構化執行請求提交與查詢 |
| `/api/v1/capabilities/*`, `/grants/*`, `/tool-specs/*` | 能力目錄、授權與工具契約 |
| `/api/v1/approvals/*` 與 user approval 表面 | 人工審批生命週期 |
| `/api/v1/context/*`, `/audit/*` | 共享狀態、歷史與稽核驗證 |
| `/api/v1/workers/*`, `/health/*` | 執行節點管理、心跳與健康分數 |
| `/api/v1/browser-admin/*`, `/deployment-admin/*` | 瀏覽器與部署的受控管理能力 |
| `/api/v1/local-admin/*`, `/portal/*` | 操作者控制台與使用者入口 |
| `/api/v1/llm/*`, `/runtime/*` | Broker-mediated 模型與 governed runtime contract |

這些 API 並非同一信任等級。local-admin、使用者、Worker 與 Agent 各自有不同驗證方式與權限邊界；新增功能時不應只看 URL 可否呼叫，也要確認使用的是哪種 principal 與 authorization path。

## 7. 安全與治理模型

專案目前的安全模型是多層而非單一防線：

1. **入口驗證**：LINE signature/worker auth、Portal token、local-admin session、agent scoped token。
2. **身分與撤銷**：principal、role、session、epoch/revocation、kill switch。
3. **能力控制**：capability catalog 與 tool spec 白名單。
4. **範圍控制**：route、path、task、user workspace 與 binding/lease。
5. **內容控制**：JSON schema、request builder、payload validation。
6. **風險控制**：policy decision、user/admin approval、dual approval。
7. **執行隔離**：Worker 邊界、受信任 adapter、Agent 容器與網路隔離。
8. **事後可證明性**：audit、execution result、verification record、artifact 與 health metrics。

其設計哲學是 fail-closed：找不到 capability、grant 過期、scope 不符、tool spec 不可用或驗證失敗時，不應退化成自由文字 shell 或直接呼叫服務。

## 8. 已落地能力與成熟度判讀

### 已形成可運作主幹

- LINE → line-worker → Broker high-level coordinator 的正式路徑。
- Broker-mediated LLM、RAG、query 與 production workflow。
- session、task、plan、capability、grant、scope、policy、approval、audit 的治理鏈。
- 文件、程式、系統骨架與網站重建的 atomic task-chain 前置邊界。
- Broker 內部 artifact handlers 與多種 Worker/Adapter 派送。
- User/Admin approval 表面、Critical 雙人審批資料模型與生命週期。
- controlled agent container 與 repo/build-test adapter 的受控執行路徑。
- SPA/backend definition-driven generator、網站爬取與重建工具鏈。

### 仍應誠實標示的界線

- Atomic task chain 目前只涵蓋四類產物型 production 工作，且 compiler 現階段是一個 step；不能宣稱已是通用自主 planner。
- Post-execution similarity/evaluation 尚未成為所有任務一致且完整的封閉迴路。
- Browser action gating 已有結構，但「所有需要登入的真實網站自動化」不是已完成能力。
- Agent 容器使用 runtime 預設 seccomp；不能宣稱已有專用 seccomp policy。
- 部分外部整合依賴真實 credentials、網路、sidecar 或 Worker 啟動，單靠 build 成功不代表 live service 已就緒。
- Function Pool、cache cluster、RAG provider、Google Drive、Azure IIS、TDX 等多數屬設定驅動或選配能力，不是每次啟動都存在。
- 管理表面已可操作多項治理功能，但不等於完整、成熟的企業級 control-plane console。
- 儲存庫同時包含獨立工具、模板與實驗/legacy 路徑；「存在於 repo」不等於「canonical production path」。

## 9. 如何閱讀與修改這個專案

### 想理解正式使用流程

依序閱讀：

1. `packages/csharp/workers/line-worker` 的 canonical sidecar 路徑；
2. `broker/Endpoints/HighLevelEndpoints.cs`；
3. `broker/Services/HighLevelCoordinator.cs`；
4. `broker/Services/Atomic/HighLevelAtomicTaskChainGate.cs`；
5. `broker-core/Services/BrokerService.cs`。

### 想理解權限為何允許或拒絕

從 `BrokerService`、`PolicyEngine`、capability/grant models、approval models 與 tool specs 反向追蹤，不要只看 endpoint handler。

### 想新增執行能力

一個完整能力通常至少需要：

1. 明確 capability identity 與 route；
2. tool spec 和 input/output schema；
3. risk/approval policy；
4. scope 定義；
5. Worker、Adapter 或 in-process handler；
6. dispatcher route；
7. audit/evidence 與錯誤語意；
8. unit、integration 或真實邊界測試。

只新增一個 endpoint 或 prompt，不算完成治理能力。

### 想新增 production 類型

除了產物 service，還要同步考慮 command/parser、draft confirmation、atomic ontology/template、compiler whitelist、validator、materializer、handler route、response composer、delivery 與 admin observability。

## 10. 建置與驗證地圖

主要命令：

```powershell
dotnet build packages/csharp/ControlPlane.slnx
dotnet run --project packages/csharp/tests/broker-tests/Broker.Tests.csproj
dotnet run --project packages/csharp/tests/broker-tests/Broker.Tests.csproj -- --integration http://localhost:{port}
```

Node scripts 另涵蓋 backend governance、BaseOrm 同步、UI state/library、LINE admin、user portal、docs、code signing 與 governed agent 驗證。瀏覽器 E2E 位於 `tests/e2e`，Worker/Agent 另有各自的 stack 或 config tests。

Integration test 需要先啟動 Broker。測試後必須停止 Broker 並清除 `broker.db`、`broker.db-shm`、`broker.db-wal` 與 `.test-output/`；新增會產生檔案的測試時，也必須把 artifact、gitignore 與 cleanup 一起納入設計。

## 11. 最終定位

Bricks4Agent 最適合被理解成一個 **Governed AI Operations Control Plane**：

- 對上，它接受人與模型的高階意圖；
- 對內，它把意圖轉成命題、能力、範圍、計畫與原子步驟；
- 對下，它只把核准後的結構化請求交給受控執行節點；
- 對事後，它保留足以回答「誰要求、系統如何解讀、為何允許、誰核准、做了什麼、結果如何」的資料。

LINE、Agent、RAG、瀏覽器、網站生成、部署與 Worker 都可以擴充或替換；只要 Broker 的治理鏈仍是唯一正式執行入口，專案的架構身分就沒有改變。

真正的完成標準也因此不是「模型成功產生一次結果」，而是：同一個結果能在明確身分、有限能力、合法範圍、必要審批與可驗證證據之下，被安全地重複執行與追查。
