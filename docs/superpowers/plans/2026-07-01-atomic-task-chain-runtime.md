# Atomic Task Chain Runtime Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Replace high-level direct production side effects with a mandatory atomic task-chain boundary for `doc_gen`, `code_gen`, `system_scaffold`, and `site_rebuild`.

**Architecture:** Add persistent atomic chain models, an explicit behavior/subject/object ontology, deterministic validation, stateless LLM verifier seams, and a three-phase chain lifecycle: `Candidate -> Preverified -> Materialized`. `HighLevelCoordinator` confirms drafts but no longer calls artifact services directly; materialized execution goes through `PlanEngine -> BrokerService -> PolicyEngine -> IExecutionDispatcher`.

**Tech Stack:** C# .NET 10.0, BaseOrm, SQLite, ASP.NET Core minimal APIs, xUnit/FluentAssertions, existing BrokerCore plan/session/capability services, existing high-level artifact services, existing LLM proxy.

---

## Execution Policy

This plan is intended for multi-agent implementation, but shared foundation files must not be edited by multiple workers at the same time.

Parallel work is allowed only when write sets are disjoint. The integration controller owns merge order, review, final verification, and conflict resolution.

Do not implement a wrapper that leaves `HighLevelCoordinator` directly calling artifact generation services. The acceptance criterion is a mandatory atomic boundary.

Do not expand the first implementation beyond the four existing production task types: `doc_gen`, `code_gen`, `system_scaffold`, and `site_rebuild`.

Do not claim full functional verification from fake verifier responses. Unit tests may use deterministic test doubles, but the final functional verifier smoke test must use a real local/provider LLM when configured; otherwise it must be reported as blocked or unavailable.

Every atomic-chain runtime path must emit structured log/audit/observation records with chain, step, trace, task, plan, node, request, approval, verifier, principal, channel, and user correlation fields. Use the project `BaseLogger` provider path where it is available; application services should continue depending on `Microsoft.Extensions.Logging.ILogger<T>`.

## Mandatory Lifecycle Correction

The initial plan is corrected to avoid creating executable records before verification.

Required lifecycle:

1. Candidate: persist `AtomicTaskChain` and `AtomicTaskStep` records only. `TaskId`, `PlanId`, `SessionId`, grants, and execution requests are null or absent.
2. Preverified: deterministic validation and stateless LLM pre-dispatch verification both pass.
3. Materialized: create `BrokerTask`, atomic execution session, capability grants, `Plan`, `PlanNode`/`PlanEdge`, and handoff in one controlled operation, then backfill chain links.

Denied candidate chains must not create task, plan, session, grant, or execution request records.

## Approval Resume Correction

Approval support is a hard dependency, not a follow-up improvement.

Required contract:

- add `NodeState.WaitingApproval = 7` while preserving existing enum values
- when `BrokerService.SubmitExecutionRequestAsync` returns `ExecutionState.PendingApproval`, `PlanEngine` sets the node to `WaitingApproval` and the plan to `Paused`
- the waiting node keeps `RequestId`
- a checkpoint stores request id, approval id, trace id, idempotency key, and chain/step ids when available
- after approval, the plan layer resumes from the already-dispatched `ExecutionRequest` returned by `BrokerService.ApproveExecutionAsync`; it must not dispatch the same request again
- after rejection, expiration, or approval-time dispatch failure, the waiting node becomes failed and downstream nodes are cancelled

Do not add a reverse dependency from `BrokerService` to `PlanEngine`. Approval endpoints should invoke a dedicated plan approval resume service after broker approval or rejection when the request belongs to a plan node.

## High-Risk Conflict Files

Only one worker may own each of these files during a round:

- `packages/csharp/broker/Services/HighLevelCoordinator.cs`
- `packages/csharp/broker-core/Services/BrokerService.cs`
- `packages/csharp/broker-core/Services/PlanEngine.cs`
- `packages/csharp/broker-core/Data/BrokerDbInitializer.cs`
- `packages/csharp/broker/Program.cs`
- `packages/csharp/broker/Endpoints/LocalAdminEndpoints.cs`

## File Structure

Create:

- `packages/csharp/broker-core/Models/AtomicTaskChain.cs`
- `packages/csharp/broker-core/Models/AtomicTaskStep.cs`
- `packages/csharp/broker-core/Models/AtomicVerificationRecord.cs`
- `packages/csharp/broker-core/Models/AtomicTaskChainEnums.cs`
- `packages/csharp/broker-core/Services/IAtomicTaskChainStore.cs`
- `packages/csharp/broker-core/Services/AtomicTaskChainStore.cs`
- `packages/csharp/broker-core/Services/IAtomicTaskChainCompiler.cs`
- `packages/csharp/broker-core/Services/AtomicTaskChainCompiler.cs`
- `packages/csharp/broker-core/Services/IAtomicTaskChainValidator.cs`
- `packages/csharp/broker-core/Services/AtomicTaskChainValidator.cs`
- `packages/csharp/broker-core/Services/IAtomicTaskChainMaterializer.cs`
- `packages/csharp/broker-core/Services/AtomicTaskChainMaterializer.cs`
- `packages/csharp/broker-core/Services/IAtomicExecutionSessionService.cs`
- `packages/csharp/broker-core/Services/AtomicExecutionSessionService.cs`
- `packages/csharp/broker-core/Services/IPlanApprovalResumeService.cs`
- `packages/csharp/broker-core/Services/PlanApprovalResumeService.cs`
- `packages/csharp/broker-core/Services/AtomicChainLogScope.cs`
- `packages/csharp/broker/Services/Atomic/AtomicIntentOntology.cs`
- `packages/csharp/broker/Services/Atomic/AtomicIntentOntologyProvider.cs`
- `packages/csharp/broker/Services/Atomic/HighLevelPropositionDecomposer.cs`
- `packages/csharp/broker/Services/Atomic/HighLevelAtomicTaskChainGate.cs`
- `packages/csharp/broker/Services/Atomic/AtomicTaskChainVerifier.cs`
- `packages/csharp/broker/Services/Atomic/AtomicTaskChainResponseComposer.cs`
- `packages/csharp/broker/Handlers/Artifact/DocumentArtifactGenerateHandler.cs`
- `packages/csharp/broker/Handlers/Artifact/CodeArtifactGenerateHandler.cs`
- `packages/csharp/broker/Handlers/Artifact/SystemScaffoldGenerateHandler.cs`
- `packages/csharp/broker/Handlers/Artifact/SiteRebuildGenerateHandler.cs`
- `packages/csharp/broker/Endpoints/AtomicTaskChainEndpoints.cs`
- `packages/csharp/broker/tool-specs/artifact.document.generate/tool.json`
- `packages/csharp/broker/tool-specs/artifact.document.generate/TOOL.md`
- `packages/csharp/broker/tool-specs/artifact.code.generate/tool.json`
- `packages/csharp/broker/tool-specs/artifact.code.generate/TOOL.md`
- `packages/csharp/broker/tool-specs/artifact.system_scaffold.generate/tool.json`
- `packages/csharp/broker/tool-specs/artifact.system_scaffold.generate/TOOL.md`
- `packages/csharp/broker/tool-specs/artifact.site_rebuild.generate/tool.json`
- `packages/csharp/broker/tool-specs/artifact.site_rebuild.generate/TOOL.md`
- `packages/csharp/tests/unit/Core/AtomicTaskChainStoreTests.cs`
- `packages/csharp/tests/unit/Core/AtomicTaskChainCompilerTests.cs`
- `packages/csharp/tests/unit/Core/AtomicTaskChainValidatorTests.cs`
- `packages/csharp/tests/unit/Core/AtomicTaskChainMaterializerTests.cs`
- `packages/csharp/tests/unit/Core/AtomicExecutionSessionServiceTests.cs`
- `packages/csharp/tests/unit/Core/AtomicChainLogScopeTests.cs`
- `packages/csharp/tests/unit/Core/PlanEngineApprovalPauseTests.cs`
- `packages/csharp/tests/unit/Core/PlanApprovalResumeServiceTests.cs`
- `packages/csharp/tests/unit/Broker/HighLevelAtomicTaskChainGateTests.cs`
- `packages/csharp/tests/unit/Broker/ArtifactCapabilityHandlerTests.cs`
- `packages/csharp/tests/integration/Api/AtomicTaskChainEndpointTests.cs`
- `packages/csharp/tests/integration/Api/HighLevelAtomicProductionRoutingTests.cs`
- `packages/csharp/tests/broker-tests/AtomicTaskChainTests.cs`

Modify:

- `packages/csharp/broker-core/Data/BrokerDbInitializer.cs`
- `packages/csharp/broker-core/Models/Enums.cs`
- `packages/csharp/broker-core/Services/IPlanService.cs`
- `packages/csharp/broker-core/Services/PlanService.cs`
- `packages/csharp/broker-core/Services/PlanEngine.cs`
- `packages/csharp/broker-core/Services/BrokerService.cs`
- `packages/csharp/broker-core/Services/TaskRuntimeDescriptor.cs`
- `packages/csharp/broker/Services/HighLevelCoordinator.cs`
- `packages/csharp/broker/Services/HighLevelExecutionIntentStore.cs`
- `packages/csharp/broker/Services/HighLevelWorkflowAdminService.cs`
- `packages/csharp/broker/Adapters/InProcessDispatcher.cs` only to delegate the four artifact routes to artifact handlers.
- `packages/csharp/broker/Program.cs`
- `packages/csharp/broker/Endpoints/HighLevelEndpoints.cs` to expose chain id and chain state in high-level process responses.
- `packages/csharp/broker/Endpoints/LocalAdminEndpoints.cs` to expose read-only chain state for system monitoring.
- `packages/csharp/broker/Endpoints/UserApprovalEndpoints.cs` to resume waiting plan nodes after user approval or rejection.
- `packages/csharp/tests/broker-tests/Program.cs`
- `docs/manuals/current-user-manual.zh-TW.md`
- `docs/manuals/current-technical-manual.zh-TW.md`
- `docs/manuals/agent-container-runbook.md`
- `docs/reports/CurrentArchitectureAndProgress-2026-06-13.md`

## Multi-Agent Development Lanes

### Lane A: Core Chain Model and Store

Owner: core-runtime worker.

Write set:

- `packages/csharp/broker-core/Models/AtomicTaskChain*.cs`
- `packages/csharp/broker-core/Services/IAtomicTaskChainStore.cs`
- `packages/csharp/broker-core/Services/AtomicTaskChainStore.cs`
- `packages/csharp/broker-core/Data/BrokerDbInitializer.cs`
- `packages/csharp/tests/unit/Core/AtomicTaskChainStoreTests.cs`

Output:

- persistent chain, step, verifier records
- nullable task id, plan id, and session id until chain materialization
- chain states for `Candidate`, deterministic deny, pre-verification deny, preverified, materialization failure, materialized, running, approval pause, completion, failure, and post-verification deny
- indexes by task id, plan id, trace id, state
- unit tests for insert, update state, list by task, list candidate chains, and verifier record linking

### Lane B: Ontology, Decomposer, Compiler, Validator

Owner: compiler worker.

Write set:

- `packages/csharp/broker/Services/Atomic/AtomicIntentOntology*.cs`
- `packages/csharp/broker/Services/Atomic/HighLevelPropositionDecomposer.cs`
- `packages/csharp/broker-core/Services/IAtomicTaskChainCompiler.cs`
- `packages/csharp/broker-core/Services/AtomicTaskChainCompiler.cs`
- `packages/csharp/broker-core/Services/IAtomicTaskChainValidator.cs`
- `packages/csharp/broker-core/Services/AtomicTaskChainValidator.cs`
- `packages/csharp/tests/unit/Core/AtomicTaskChainCompilerTests.cs`
- `packages/csharp/tests/unit/Core/AtomicTaskChainValidatorTests.cs`

Output:

- deterministic proposition templates for `doc_gen`, `code_gen`, `system_scaffold`, `site_rebuild`
- explicit behavior/subject/object whitelist
- compiled step-to-plan draft output, without persisting `PlanNode` or `PlanEdge` before materialization
- validator rejection reasons for unknown whitelist item, route mismatch, missing scope, cyclic dependencies, and missing capability

### Lane B2: Materializer, Session, Grants, and Log Scope

Owner: materializer worker.

Write set:

- `packages/csharp/broker-core/Services/IAtomicTaskChainMaterializer.cs`
- `packages/csharp/broker-core/Services/AtomicTaskChainMaterializer.cs`
- `packages/csharp/broker-core/Services/IAtomicExecutionSessionService.cs`
- `packages/csharp/broker-core/Services/AtomicExecutionSessionService.cs`
- `packages/csharp/broker-core/Services/AtomicChainLogScope.cs`
- `packages/csharp/tests/unit/Core/AtomicTaskChainMaterializerTests.cs`
- `packages/csharp/tests/unit/Core/AtomicExecutionSessionServiceTests.cs`
- `packages/csharp/tests/unit/Core/AtomicChainLogScopeTests.cs`

Output:

- one controlled materialization operation that creates task, session, grants, plan, nodes, edges, and handoff only after `Preverified`
- no task, plan, session, grant, or execution request records for denied candidate chains
- atomic-chain log scope helper that consistently carries chain id, step id, trace id, task id, plan id, node id, request id, approval id, verifier record id, principal id, channel, and user id
- unit tests for successful materialization, failed materialization state, denied candidate non-materialization, and log scope key consistency

### Lane C: Verifier and Response Gate

Owner: verifier worker.

Write set:

- `packages/csharp/broker/Services/Atomic/AtomicTaskChainVerifier.cs`
- `packages/csharp/broker/Services/Atomic/AtomicTaskChainResponseComposer.cs`
- `packages/csharp/tests/unit/Broker/HighLevelAtomicTaskChainGateTests.cs`

Output:

- pre-dispatch stateless LLM verifier seam using `ILlmProxyService`
- post-completion verifier seam using `ILlmProxyService`
- strict JSON parser with deny-on-invalid behavior
- deterministic in-memory verifier test doubles for parser/thresholds
- real local/provider LLM smoke test path documented for final verification when LLM is enabled
- final verification rule that fake verifier responses cannot be used to claim complete functional verification

### Lane D: Plan Engine Approval Pause/Resume

Owner: plan-engine worker.

Write set:

- `packages/csharp/broker-core/Models/Enums.cs`
- `packages/csharp/broker-core/Services/IPlanService.cs`
- `packages/csharp/broker-core/Services/PlanService.cs`
- `packages/csharp/broker-core/Services/PlanEngine.cs`
- `packages/csharp/broker-core/Services/BrokerService.cs`
- `packages/csharp/broker-core/Services/IPlanApprovalResumeService.cs`
- `packages/csharp/broker-core/Services/PlanApprovalResumeService.cs`
- `packages/csharp/tests/unit/Core/PlanEngineApprovalPauseTests.cs`
- `packages/csharp/tests/unit/Core/PlanApprovalResumeServiceTests.cs`

Output:

- `PendingApproval` no longer marks a plan failed
- `NodeState.WaitingApproval = 7`
- plan pauses with node request id, approval id, trace id, idempotency key, and chain/step metadata in checkpoints
- approval completion resumes the affected node and plan from the existing execution request without duplicate dispatch
- approval rejection, expiration, or approval-time dispatch failure fails the node and cancels downstream nodes
- tests for allow, approval pause, approval resume, rejection, expiration, dispatch failure, and downstream cancellation

### Lane E: Artifact Capability Adapters

Owner: adapter worker.

Write set:

- `packages/csharp/broker/Handlers/Artifact/*.cs`
- `packages/csharp/broker/tool-specs/artifact.*`
- `packages/csharp/tests/unit/Broker/ArtifactCapabilityHandlerTests.cs`

Output:

- artifact capabilities that wrap existing high-level artifact services
- exact routes:
  - `artifact_document_generate`
  - `artifact_code_generate`
  - `artifact_system_scaffold_generate`
  - `artifact_site_rebuild_generate`
- tool specs with active/ready status, schemas, scope, risk, and approval policy
- tests that handlers perform real temp-workspace file/package outputs where applicable

### Lane F: High-Level Coordinator Integration

Owner: coordinator worker.

Write set:

- `packages/csharp/broker/Services/HighLevelCoordinator.cs`
- `packages/csharp/broker/Services/HighLevelExecutionIntentStore.cs`
- `packages/csharp/broker/Services/HighLevelWorkflowAdminService.cs`
- `packages/csharp/broker/Endpoints/HighLevelEndpoints.cs`
- `packages/csharp/tests/integration/Api/HighLevelAtomicProductionRoutingTests.cs`

Output:

- `ConfirmDraft` builds execution intent as an in-memory candidate, then inserts the atomic gate before executable intent/task/plan/handoff persistence
- direct calls to `_documentArtifactService`, `_codeArtifactService`, `_systemScaffoldService`, `_siteRebuildService` are removed from coordinator production flow
- response includes task id, plan id, chain id, and pending/running/completed status
- integration test proves high-level production creates a candidate chain first, then materializes task/plan/nodes only after verification
- integration test proves denied verification does not create task, plan, session, grant, handoff, or execution request records
- integration test proves artifact services are reached only through capability handler dispatch, not directly from coordinator production flow

### Lane G: Admin, Docs, and End-to-End Verification

Owner: integration/documentation worker.

Write set:

- `packages/csharp/broker/Endpoints/AtomicTaskChainEndpoints.cs`
- `packages/csharp/broker/Endpoints/LocalAdminEndpoints.cs`
- `packages/csharp/broker/Endpoints/UserApprovalEndpoints.cs`
- `packages/csharp/tests/integration/Api/AtomicTaskChainEndpointTests.cs`
- `packages/csharp/tests/broker-tests/AtomicTaskChainTests.cs`
- `packages/csharp/tests/broker-tests/Program.cs`
- `docs/manuals/current-user-manual.zh-TW.md`
- `docs/manuals/current-technical-manual.zh-TW.md`
- `docs/manuals/agent-container-runbook.md`
- `docs/reports/CurrentArchitectureAndProgress-2026-06-13.md`

Output:

- chain read/status endpoints
- admin-visible chain state
- user and technical manual updates
- broker console test registration
- final verification script notes

## Implementation Rounds

### Round 0: Baseline and Branch Hygiene

- [ ] Confirm branch and worktree.

Run:

```powershell
git status --short --branch
```

Expected:

- branch is `main_0626` or a new feature branch from it
- working tree changes are known before edits begin

- [ ] Run baseline verification before code changes.

Run:

```powershell
dotnet build packages/csharp/ControlPlane.slnx
dotnet test packages/csharp/tests/unit/Unit.Tests.csproj
dotnet test packages/csharp/tests/integration/Integration.Tests.csproj
dotnet run --project packages/csharp/tests/broker-tests/Broker.Tests.csproj
```

Expected:

- build succeeds
- unit and integration tests pass
- broker console tests pass

### Round 1: Foundation

Parallel lanes:

- Lane A: core chain model/store
- Lane B: ontology/compiler/validator tests and skeleton
- Lane D: PlanEngine approval tests only, no production changes until Lane A model is merged

Checkpoints:

- [ ] `AtomicTaskChainStoreTests` pass.
- [ ] `AtomicTaskChainCompilerTests` pass for deterministic templates.
- [ ] `AtomicTaskChainValidatorTests` reject invalid whitelist/capability/route/scope.
- [ ] `PlanEngineApprovalPauseTests` initially fail against current behavior, proving the gap.
- [ ] candidate chains keep task id, plan id, and session id null.

Run:

```powershell
dotnet test packages/csharp/tests/unit/Unit.Tests.csproj --filter "FullyQualifiedName~AtomicTaskChain|FullyQualifiedName~PlanEngineApproval"
```

Expected:

- foundation tests pass after implementation
- no production artifact generation path is modified in this round

### Round 2: Verifier, Materializer, Session, Grants, and Log Scope

Parallel lanes:

- Lane C: stateless verifier seams
- Lane B: compiler emits required capability grant templates
- Lane B2: atomic execution session, materializer, and log scope service

Checkpoints:

- [ ] pre-dispatch verifier denies invalid JSON, low score, overreach, and missing purpose
- [ ] post-completion verifier denies unsupported final response claims
- [ ] materializer creates `BrokerTask`, `ContainerSession`, `CapabilityGrant`, `Plan`, nodes, edges, and handoff only after chain state is `Preverified`
- [ ] deterministic deny and verifier deny create no task, plan, session, grant, handoff, or execution request records
- [ ] materialization failure moves chain to `MaterializationFailed` and creates no execution request records
- [ ] atomic execution session creates `ContainerSession` and `CapabilityGrant` records scoped to task/workspace
- [ ] atomic-chain log scope emits the required correlation keys
- [ ] route in every generated payload equals `Capability.Route`

Run:

```powershell
dotnet test packages/csharp/tests/unit/Unit.Tests.csproj --filter "FullyQualifiedName~AtomicTaskChain|FullyQualifiedName~AtomicExecutionSession|FullyQualifiedName~AtomicChainLogScope"
```

Expected:

- no LLM network call is required for unit tests
- verifier interface is ready for real LLM smoke in final verification

### Round 3: Approval-Aware Plan Execution

Single owner:

- Lane D only, because `PlanEngine` and `BrokerService` are shared control-plane files.

Checkpoints:

- [ ] `PlanEngine` pauses plan on `ExecutionState.PendingApproval`
- [ ] pending approval sets node state to `WaitingApproval` and plan state to `Paused`
- [ ] `PlanApprovalResumeService` finds waiting node by request id
- [ ] approval rejection marks node failed and cancels downstream nodes
- [ ] approval success resumes the node from the existing approved execution request without duplicate dispatch
- [ ] approval expiration and approval-time dispatch failure fail the node and cancel downstream nodes
- [ ] idempotency key remains stable across resume

Run:

```powershell
dotnet test packages/csharp/tests/unit/Unit.Tests.csproj --filter "FullyQualifiedName~PlanEngineApproval|FullyQualifiedName~PlanApprovalResume"
```

Expected:

- approval pause/resume tests pass

### Round 4: Artifact Capability Adapters

Parallel lanes:

- Lane E: handlers/tool specs
- Lane C: response composer evidence contract
- Lane G: endpoint read model draft

Checkpoints:

- [ ] artifact capabilities exist and sync into capability catalog
- [ ] artifact handlers create real temp artifacts in tests
- [ ] old seeded repo/build route names remain `apply_patch` and `run_build_test`
- [ ] no new logic is added directly to `HighLevelCoordinator`

Run:

```powershell
dotnet test packages/csharp/tests/unit/Unit.Tests.csproj --filter "FullyQualifiedName~ArtifactCapability|FullyQualifiedName~AtomicTaskChain"
node tools/agent/tests/test-execution-adapter-config.js
```

Expected:

- artifact handler tests pass
- execution adapter route config still passes

### Round 5: High-Level Coordinator Cutover

Single owner:

- Lane F only, because `HighLevelCoordinator.cs` is the main conflict file.

Checkpoints:

- [ ] `ConfirmDraft` calls atomic gate before persisting executable intent/task/plan/handoff
- [ ] coordinator no longer calls artifact services directly after confirmation
- [ ] confirmed production creates a candidate chain before task, plan, session, grant, and handoff materialization
- [ ] accepted production backfills chain id, task id, plan id, plan nodes, and handoff after preverification
- [ ] failed pre-dispatch verification returns a non-dispatched result
- [ ] failed pre-dispatch verification leaves task, plan, session, grant, handoff, and execution request tables unchanged for that draft
- [ ] post-completion response is evidence-backed

Run:

```powershell
dotnet test packages/csharp/tests/integration/Integration.Tests.csproj --filter "FullyQualifiedName~HighLevelAtomicProductionRouting"
```

Expected:

- high-level production integration passes
- test asserts artifact services are reached only through capability/plan path

### Round 6: Admin/API/Docs

Parallel lanes:

- Lane G: endpoints and docs
- Lane C: real LLM smoke documentation
- Lane E: broker console test registration

Checkpoints:

- [ ] `/api/v1/atomic-task-chains/*` exposes chain status, steps, verification records, and linked task/plan ids
- [ ] local admin can inspect chain state without needing permission-admin rights
- [ ] user approval and local-admin approval endpoints call the plan approval resume service when the approved or rejected request belongs to a waiting plan node
- [ ] system monitoring shows atomic-chain log/audit/observation correlation fields
- [ ] user manual explains that production work is now queued/verified instead of directly generated
- [ ] technical manual documents n8n comparison and the mandatory boundary
- [ ] runbook documents worker/function-pool requirements for adapter-backed chain steps

Run:

```powershell
dotnet test packages/csharp/tests/integration/Integration.Tests.csproj --filter "FullyQualifiedName~AtomicTaskChainEndpoint"
dotnet run --project packages/csharp/tests/broker-tests/Broker.Tests.csproj
```

Expected:

- endpoints pass
- broker console test count includes atomic chain checks

### Round 7: Full Verification

Run:

```powershell
dotnet build packages/csharp/ControlPlane.slnx
dotnet test packages/csharp/tests/unit/Unit.Tests.csproj
dotnet test packages/csharp/tests/integration/Integration.Tests.csproj
dotnet run --project packages/csharp/tests/broker-tests/Broker.Tests.csproj
dotnet run --project packages/csharp/broker/verify/Broker.Verify.csproj
node tools/agent/tests/test-execution-adapter-config.js
npm run validate:agent-governed
npm run validate:backend-governance
node tools/scripts/validate-line-admin.mjs
```

If FunctionPool and signed workers are available, also run:

```powershell
dotnet run --project packages/csharp/broker/Broker.csproj
dotnet run --project packages/csharp/tests/broker-tests/Broker.Tests.csproj -- --integration http://localhost:{port}
```

If LLM proxy is enabled and configured, run one real verifier smoke flow:

- submit a production draft that compiles to `doc_gen`
- confirm it
- verify that the pre-dispatch verifier stores a real model name and decision
- verify that post-completion verifier stores a real model name and release/repair decision
- verify that fake verifier responses were not used for the functional smoke result

Expected:

- all automated tests pass
- integration evidence proves no high-level direct artifact generation
- integration evidence proves denied chains do not create executable records
- approval pause/resume evidence proves no duplicate dispatch
- atomic-chain log/audit/observation records include required correlation fields
- real verifier smoke passes when LLM is enabled
- any unavailable external service or LLM is reported as unavailable, not claimed as tested

## Multi-Agent Dispatch Order

Use this order when implementation starts:

1. Spawn Lane A, Lane B, and Lane D-test-only workers in parallel.
2. Integrate Lane A first because DB/model types unblock all other lanes.
3. Integrate Lane B compiler/validator.
4. Spawn Lane B2 and Lane C in parallel after the chain model and compiler contracts are stable.
5. Integrate Lane B2 materializer before any coordinator cutover.
6. Integrate Lane D production pause/resume changes after materializer/session contracts are clear.
7. Spawn Lane E artifact adapters and Lane G endpoint/docs in parallel.
8. Run Lane F coordinator cutover as a single-owner task.
9. Run final integration review and verification in the main controller session.

## Review Gates

Every worker result must pass:

- spec compliance review
- code quality review
- focused tests for that lane
- no broad unrelated refactors
- no direct secret exposure
- no new generated artifacts left untracked or undocumented

Final merge gate:

- all direct generation calls are removed from coordinator production confirmation
- all production side effects are represented by atomic steps
- denied candidate chains create no task, plan, session, grant, handoff, or execution request records
- every atomic step has behavior/subject/object/capability mapping
- every dispatched step has a policy decision and execution request
- approval-gated steps pause and resume without duplicate dispatch
- pre-dispatch and post-completion verifier records are persisted
- fake verifier responses are not used to claim complete functional verification
- atomic-chain log/audit/observation records include required correlation fields
- manuals match observed behavior

## Execution Status - 2026-07-01

Implemented in the current working tree:

- Atomic chain persistence models/store, compiler, validator, execution session, materializer, approval resume service, and log scope helpers.
- Deterministic task templates for `doc_gen`, `code_gen`, `system_scaffold`, and `site_rebuild`.
- Dot-style capability ids with separate broker routes: `artifact.document.generate` -> `artifact_document_generate`, `artifact.code.generate` -> `artifact_code_generate`, `artifact.system_scaffold.generate` -> `artifact_system_scaffold_generate`, and `artifact.site_rebuild.generate` -> `artifact_site_rebuild_generate`.
- Artifact route handlers registered through `IRouteHandler` and `InProcessDispatcher.CanHandle`.
- `HighLevelCoordinator.ConfirmDraft` now enters `HighLevelAtomicTaskChainGate` before executable intent/task/plan/handoff persistence and no longer directly calls the four artifact generation services after confirmation.
- `HighLevelAtomicTaskChainGate` performs deterministic validation, stateless verifier calls, materialization, plan execution, post-completion verification, and evidence-backed artifact replies from execution result payloads.
- Verify harness fakes now dispatch real artifact handlers and expose the resulting `ExecutionRequest.ResultPayload` to the gate.
- `/api/v1/atomic-task-chains/*` and `/api/v1/local-admin/atomic-task-chains*` expose read-only chain summaries, details, steps, and verification records.
- WDAC test repair script now includes the broker verify runtime root.

Verification completed:

- `dotnet build packages/csharp/ControlPlane.slnx` passed.
- `dotnet test packages/csharp/tests/unit/Unit.Tests.csproj --no-build --no-restore` passed: 458/458.
- `dotnet test packages/csharp/tests/integration/Integration.Tests.csproj --no-build --no-restore` passed: 27/27.
- `dotnet run --no-build --project packages/csharp/tests/broker-tests/Broker.Tests.csproj` passed: broker console suite 208/208 plus artifact/query/browser/deploy/container/approval sections.
- `dotnet run --no-build --project packages/csharp/broker/verify/Broker.Verify.csproj` passed; live TDX section skipped because TDX is not configured.
- `npm run validate:agent-governed` passed.
- `npm run validate:backend-governance` passed.
- `npm run validate:line-admin` passed.
- `npm run validate:user-portal` passed.
- `node tools/agent/tests/test-execution-adapter-config.js` passed.
- `npm run validate:baseorm-sync` passed.
- `npm run validate:code-signing-flow` passed.
- Real-provider verifier prompt smoke passed against Ollama `qwen3.6:latest`; the model returned parseable JSON with `decision=allow` and `score=0.95`.

Blocked / not yet complete:

- Full live broker flow with real verifier was not run as a long-running broker integration scenario; `Broker.Verify` uses deterministic local fakes for some service seams and skips live TDX when TDX credentials are unavailable.
