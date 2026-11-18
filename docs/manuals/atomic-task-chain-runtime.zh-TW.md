# Atomic Task Chain Runtime 手冊

Date: 2026-07-01
Status: current runtime/API manual
Reviewed: 2026-11-18 against `HighLevelAtomicTaskChainGate`, `AtomicTaskChainEndpoints`, `LocalAdminEndpoints`, `PlanEngine`, and atomic broker-core models

## 1. 目的

Atomic task chain 是本機 artifact production 入口到實際副作用之間的強制邊界。LINE、Portal 或未來前台入口收到使用者需求後，不能直接呼叫文件、程式碼、系統雛形或網站重製服務；必須先轉成可驗證的原子任務鏈，再經過 broker 的 policy、execution request、audit 與 result evidence。

Governed 模式的 `system_scaffold` 維持 `GovernedGenerationLauncher` 與隔離 generation worker 流程；只有 Legacy 模式的雛形生成進入本機 atomic artifact 路徑。

目前第一階段涵蓋下列本機 production task：

| Task type | Capability id | Broker route |
| --- | --- | --- |
| `doc_gen` | `artifact.document.generate` | `artifact_document_generate` |
| `code_gen` | `artifact.code.generate` | `artifact_code_generate` |
| `system_scaffold`（Legacy） | `artifact.system_scaffold.generate` | `artifact_system_scaffold_generate` |
| `site_rebuild` | `artifact.site_rebuild.generate` | `artifact_site_rebuild_generate` |

## 2. Runtime 流程

1. `HighLevelCoordinator` 建立或更新使用者 draft。
2. 使用者確認本機 artifact 任務後，`ConfirmDraft` 進入 `HighLevelAtomicTaskChainGate`。
3. Gate 將 draft 拆成 deterministic proposition。
4. Compiler 產生原子 step，包含 behavior、subject、object、capability id、route、payload。
5. Validator 驗證 whitelist、route/capability 一致性、scope、dependency DAG。
6. Stateless verifier 透過 `IAtomicVerificationClient` 做 pre-dispatch alignment check。
7. 通過後才 materialize `BrokerTask`、atomic execution session、capability grant、`Plan`、`PlanNode`/`PlanEdge`。
8. `PlanEngine` 送出 governed execution request，由 broker policy 與 dispatcher 執行。
9. 完成後 gate 收集 `ExecutionRequest.ResultPayload` 作為 evidence，做 post-completion verification。
10. 回覆使用者時使用 execution result payload 組成 artifact summary，不用無根據的自然語言聲稱。

被 deterministic validator 或 pre-dispatch verifier 拒絕的 chain 不會建立 task、plan、session、grant、handoff 或 execution request。

## 3. 狀態

| State | 說明 |
| --- | --- |
| `Candidate` | 只有 chain/step 已保存，尚未產生可執行資源 |
| `DeterministicallyDenied` | whitelist、route、scope 或 DAG 驗證失敗 |
| `PreVerificationDenied` | stateless verifier 判定不符合使用者目的 |
| `Preverified` | deterministic 與 pre-dispatch verification 通過 |
| `MaterializationFailed` | 建立 task/plan/session/grant 失敗 |
| `Materialized` | 可執行資源已建立並回寫 chain |
| `Running` | plan 正在執行 |
| `PausedForApproval` | plan node 等待 approval |
| `Completed` | plan 完成且 post verification 通過 |
| `Failed` | plan failed/cancelled |
| `PostVerificationDenied` | 結果 evidence 不足以支持回覆 |

## 4. API

一般 read-only API：

```http
GET /api/v1/atomic-task-chains?limit=50&state=Completed
GET /api/v1/atomic-task-chains?task_id=task_xxx
GET /api/v1/atomic-task-chains?plan_id=plan_xxx
GET /api/v1/atomic-task-chains/{chainId}
```

Local-admin 監控入口：

```http
GET /api/v1/local-admin/atomic-task-chains
GET /api/v1/local-admin/atomic-task-chains/{chainId}
```

Local-admin atomic chain read endpoints 需要 `system.monitor.read` 或 `audit.read`，不需要 permission-admin 角色。

High-level process response 會包含：

```json
{
  "atomic_chain_id": "atchain_xxx",
  "atomic_chain_state": "Completed"
}
```

## 5. Verifier

正式 DI 使用：

```text
IAtomicVerificationClient -> LlmAtomicVerificationClient
```

它透過 broker `ILlmProxyService` 呼叫目前設定的 provider。預設本機設定是：

```text
Provider: ollama
BaseUrl: http://localhost:11434
DefaultModel: qwen3.6:latest
```

2026-07-01 本機 smoke 已確認 Ollama `qwen3.6:latest` 可回傳 parseable JSON verifier response。完整 broker verify harness 仍使用 deterministic fakes 覆蓋部分 seam；若要做 full live broker + real verifier flow，需要另起 broker 並送真實 high-level production confirm。

## 6. 驗證命令

建置與測試：

```powershell
dotnet build packages/csharp/ControlPlane.slnx
dotnet build packages/csharp/broker/verify/Broker.Verify.csproj
npm run signing:assemblies
dotnet test packages/csharp/tests/unit/Unit.Tests.csproj --no-build --no-restore
dotnet test packages/csharp/tests/integration/Integration.Tests.csproj --no-build --no-restore
dotnet run --no-build --project packages/csharp/tests/broker-tests/Broker.Tests.csproj
dotnet run --no-build --project packages/csharp/broker/verify/Broker.Verify.csproj
npm run validate:backend-governance
npm run validate:line-admin
npm run validate:user-portal
node tools/agent/tests/test-execution-adapter-config.js
```

Windows Smart App Control / WDAC 主機若仍封鎖 broker verify、unit、integration 或 broker-tests runtime，先用系統管理員 PowerShell 部署 supplemental policy：

```powershell
npm run signing:wdac-repair-tests -- -Deploy
```

`signing:wdac-repair-tests` 目前涵蓋 broker runtime、broker verify runtime、broker-tests、unit-tests、integration-tests。

## 7. 目前限制

- 第一階段只涵蓋 `doc_gen`、`code_gen`、`system_scaffold`、`site_rebuild`。
- 目前不是讓 LLM 任意產生 workflow graph；proposition template 是 deterministic。
- In-process artifact handlers 已可執行四種 artifact route；若未來改成 FunctionPool/worker-backed route，需要確保 worker readiness、capability route 與 policy grant 都同步。
- `Broker.Verify` 的 high-level artifact flow 使用 fake verifier client；它驗證 handler/gate/結果 payload 串接，不代表完整 live-provider semantic verification。
