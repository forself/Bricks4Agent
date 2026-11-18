# Atomic Task Chain Runtime Design

Date: 2026-07-01

## Goal

Make production work from LINE, Portal, and future interactive entrypoints pass through a mandatory atomic task-chain boundary before any side effect occurs.

The entrypoint agent must convert a user request into ordered propositions, convert propositions into whitelisted behavior / subject / object items, compile those items into governed execution steps, validate the chain deterministically, run stateless LLM alignment checks before dispatch, and verify the final response against the original request after execution.

## Decision

Use a mandatory atomic boundary, not a wrapper around the existing direct generation path.

The first implementation should still reuse existing artifact generation services, but only behind capability adapters. `HighLevelCoordinator` must stop calling document/code/scaffold/site generation services directly. Its production responsibility becomes: draft confirmation, execution intent creation, atomic chain gate, task/plan/handoff persistence, and dispatch orchestration.

## Feasibility Corrections and Hard Constraints

This design is feasible only if the first implementation is constrained to the four existing production task types:

- `doc_gen`
- `code_gen`
- `system_scaffold`
- `site_rebuild`

The first implementation must not attempt a generic workflow platform, arbitrary user-authored workflows, or unbounded LLM-created execution graphs.

The atomic boundary has three required phases:

1. Candidate phase: persist an `AtomicTaskChain` and `AtomicTaskStep` records without task id, plan id, session id, capability grants, or dispatchable side effects.
2. Preverified phase: deterministic validation and stateless LLM pre-dispatch verification both pass.
3. Materialized phase: in one controlled materialization operation, create the `BrokerTask`, atomic execution session, capability grants, `Plan`, `PlanNode`/`PlanEdge` records, handoff, and backfill the chain links.

If deterministic validation or pre-dispatch verification denies the chain, no task, plan, session, grant, or execution request may be created. If materialization fails after preverification, the chain must move to `MaterializationFailed` and must not dispatch.

## n8n Reference

n8n is a useful reference for execution runtime shape, but not for security authority.

Relevant patterns to adopt:

- Workflow graph: n8n models work as connected nodes; Bricks4Agent should model this as `AtomicTaskChain -> AtomicTaskStep -> PlanNode/PlanEdge`.
- Data at each step: n8n exposes node input/output and execution logs; Bricks4Agent should store step input/output/evidence through execution requests, checkpoints, audit events, and observation events.
- Queue mode: n8n separates UI/API/webhook intake from workers in queue mode; Bricks4Agent should keep Broker as control plane and worker/adapter execution behind dispatch.
- Monitoring: n8n exposes health, readiness, and metrics endpoints; Bricks4Agent should expose chain/dispatcher/worker readiness and metrics through existing health/admin surfaces.

Boundaries not to copy:

- n8n lets users design workflows directly; Bricks4Agent must not let an LLM freely create an executable graph without whitelist and policy validation.
- n8n node definitions are operational primitives; Bricks4Agent capabilities are security-governed actions with scope, risk, approval, quota, audit, and tool-spec state.
- n8n execution success is not enough for this system; Bricks4Agent also needs semantic alignment verification before and after execution.

Reference docs:

- n8n data flow: https://docs.n8n.io/data/
- n8n execution settings: https://docs.n8n.io/hosting/configuration/environment-variables/executions/
- n8n queue mode: https://docs.n8n.io/deploy/host-n8n/configure-n8n/scaling/enable-queue-mode
- n8n monitoring: https://docs.n8n.io/hosting/logging-monitoring/monitoring/

## Current Architecture Anchors

Existing components to reuse:

- `packages/csharp/broker/Services/HighLevelCoordinator.cs`
  - Current production confirmation point.
  - Current problem: `ConfirmDraft` creates task/plan/handoff, then directly calls artifact generation services for `doc_gen`, `code_gen`, `system_scaffold`, and `site_rebuild`.
- `packages/csharp/broker/Services/HighLevelExecutionIntentStore.cs`
  - Persists promoted high-level execution intent in `SharedContextEntry`.
- `packages/csharp/broker-core/Services/PlanService.cs`
  - Existing DAG CRUD, node/edge validation, and checkpoint creation.
- `packages/csharp/broker-core/Services/PlanEngine.cs`
  - Existing governed node execution through `BrokerService.SubmitExecutionRequestAsync`.
- `packages/csharp/broker-core/Services/BrokerService.cs`
  - Existing PEP path: session, grant, capability, policy, approval, dispatch, audit.
- `packages/csharp/broker/Services/ToolSpecRegistry.cs`
  - Existing tool spec registry and capability binding source.
- `packages/csharp/broker/Services/ToolSpecCapabilitySyncService.cs`
  - Existing tool-spec-to-capability sync.
- `packages/csharp/broker-core/Services/ObservationService.cs`
  - Existing runtime observation stream.

## Required New Components

### Atomic Task Chain Model

Add persistent chain records in broker-core:

- `AtomicTaskChain`
- `AtomicTaskStep`
- `AtomicVerificationRecord`

The chain stores the original request, draft id, nullable task id, nullable plan id, nullable session id, source channel/user, chain state, risk summary, pre-dispatch verification result, post-completion verification result, and evidence references.

Task id, plan id, and session id remain null until the chain reaches `Materialized`.

Required chain states:

- `Candidate`
- `DeterministicallyDenied`
- `PreVerificationDenied`
- `Preverified`
- `MaterializationFailed`
- `Materialized`
- `Running`
- `PausedForApproval`
- `Completed`
- `Failed`
- `PostVerificationDenied`

Each step stores:

- proposition id
- behavior id
- subject id
- object id
- capability id
- route
- request payload
- expected effect
- required evidence
- dependency ids
- compiled plan node id
- policy/risk summary

### Atomic Intent Ontology

Add a broker service that defines the whitelist:

- behaviors, such as `create`, `modify`, `read`, `generate`, `deliver`, `verify`
- subjects, such as `document_artifact`, `code_artifact`, `system_scaffold`, `site_package`, `repository`, `build`, `rag_collection`
- objects, such as `managed_workspace`, `artifact_file`, `download_record`, `repo_patch`, `build_command`
- allowed behavior/subject/object/capability combinations

The ontology must derive capability metadata from `Capability` and tool specs where possible, but the behavior/subject/object whitelist must be explicit and versioned.

### Proposition Decomposer

Add `HighLevelPropositionDecomposer`.

For the first implementation, production task types use deterministic templates:

- `doc_gen`
- `code_gen`
- `system_scaffold`
- `site_rebuild`

The decomposer may use LLM assistance later, but the first mandatory boundary should not depend on unbounded LLM-generated steps for core artifact generation.

### Atomic Chain Compiler

Add `AtomicTaskChainCompiler`.

It converts propositions and ontology matches into:

- persisted `AtomicTaskChain`
- persisted `AtomicTaskStep`
- `PlanNode` and `PlanEdge` records
- task runtime capability grants

The compiler must produce payloads whose `route` or `tool_name` exactly matches `Capability.Route`. This is required by `PolicyEngine`.

### Deterministic Validator

Add `AtomicTaskChainValidator`.

It rejects chains when:

- a behavior/subject/object item is not in the whitelist
- a capability does not exist or is blocked by tool spec status
- a step route does not match `Capability.Route`
- required scope is missing or not under the managed workspace
- dependency references are invalid
- the compiled graph is cyclic
- required workers/adapters are unavailable for capabilities that cannot run in-process
- aggregate risk requires approval but no approval path exists

### Stateless LLM Verifiers

Add `AtomicTaskChainVerifier`.

Pre-dispatch verifier:

- receives original request, draft summary, compiled chain, deterministic validation summary, and ontology labels
- returns schema-validated JSON with decision, alignment score, missing requirements, overreach, and reasoning
- cannot call tools
- cannot access conversation memory
- cannot override deterministic deny

Post-completion verifier:

- receives original request, compiled chain, execution evidence, artifact metadata, and draft response
- returns schema-validated JSON with response decision, coverage score, unsupported claims, missing results, and suggested final response
- cannot release content if evidence does not support the final response

### Atomic Execution Session

Current high-level confirmation does not naturally carry a scoped-token session. Plan execution through `BrokerService` requires session and grants. Add `AtomicExecutionSessionService` to create a system-managed session and capability grants for the confirmed task after the atomic chain reaches `Preverified` and before it reaches `Materialized`.

This is not a bypass. The session and grants must be persisted as normal `ContainerSession` and `CapabilityGrant` records, scoped to the task and managed workspace, then consumed through `BrokerService.SubmitExecutionRequestAsync`.

### Approval-Aware Plan Execution

`PlanEngine` currently treats `PendingApproval` as a non-final unexpected state. Atomic chains must support approval pauses.

Required behavior:

- add `NodeState.WaitingApproval = 7`, leaving existing enum values stable
- if a node returns `PendingApproval`, set the node state to `WaitingApproval`
- set the plan state to `Paused`
- persist a checkpoint that links plan id, node id, execution request id, approval id, trace id, and idempotency key
- after approval dispatch succeeds, resume the node and plan from persisted state without issuing a duplicate execution request
- after approval rejection, expiration, or approval-time dispatch failure, mark the node failed and cancel downstream nodes
- preserve idempotency keys and checkpoint evidence

`BrokerService.ApproveExecutionAsync` already dispatches approved requests. The plan layer must therefore resume from the resulting `ExecutionRequest` state instead of dispatching again. Add a plan approval resume contract, such as `PlanApprovalResumeService.ResumeByRequestIdAsync(requestId, cancellationToken)`, that locates the waiting plan node by `request_id`, records final node evidence, and continues downstream execution.

Approval endpoints and local-admin approval endpoints must call this resume contract after broker approval or rejection when the request belongs to a plan node. This avoids adding a hard dependency from `BrokerService` back to `PlanEngine`.

### Legacy Artifact Capability Adapters

Wrap existing high-level artifact services behind capabilities:

- `artifact.document.generate`
- `artifact.code.generate`
- `artifact.system_scaffold.generate`
- `artifact.site_rebuild.generate`

The first version may call existing services internally, but only from handlers behind `BrokerService` dispatch. The coordinator must not call those services directly.

## Observability and Log Requirements

Atomic chains are part of the trust boundary. Every chain operation must emit structured log/audit/observation records with these correlation fields when available:

- `chain_id`
- `step_id`
- `trace_id`
- `task_id`
- `plan_id`
- `node_id`
- `request_id`
- `approval_id`
- `verifier_record_id`
- `principal_id`
- `source_channel`
- `source_user_id`

The implementation should use the project log abstraction based on `BaseLogger` where it is available, and must not introduce log types whose names collide with .NET logging primitives. Log records must be readable from the system monitoring/admin path without granting permission-management rights.

## Verifier Test Boundary

Unit tests may use deterministic verifier test doubles for parser, threshold, and deny/allow behavior.

Functional verification cannot be claimed complete with fake verifier responses only. If a real local or provider LLM is unavailable, the final verification result must report the verifier smoke test as blocked or unavailable. When LLM is enabled, the smoke test must persist the real model name, verifier decision, score, and evidence digest.

## Data Flow

1. LINE or Portal command reaches `HighLevelCoordinator`.
2. Coordinator creates or confirms a production draft.
3. Promotion gate confirms the draft can become executable.
4. Coordinator builds an execution intent candidate.
5. `HighLevelPropositionDecomposer` creates ordered propositions.
6. `AtomicTaskChainCompiler` maps propositions to whitelisted atomic steps and persists a `Candidate` chain without task, plan, session, grant, or execution request records.
7. `AtomicTaskChainValidator` performs deterministic validation.
8. `AtomicTaskChainVerifier` performs pre-dispatch stateless LLM alignment check.
9. Materialization creates task, atomic session, capability grants, plan, plan nodes, handoff, and backfills chain records.
10. `PlanEngine` executes nodes through `BrokerService`.
11. Broker records execution requests, approvals, results, checkpoints, audit, and observations.
12. Approval-gated nodes pause as `WaitingApproval` and resume through the plan approval resume contract after approval or rejection.
13. `AtomicTaskChainVerifier` performs post-completion verification.
14. Coordinator releases a final response only if post-verification passes.

## Failure Handling

- Deterministic validation deny: no task/plan dispatch; return a concise refusal with reason code.
- Pre-dispatch LLM deny: no task/plan dispatch; store verifier evidence and return a request-revision message.
- Capability approval required: plan pauses until approval is granted or rejected.
- Execution failure: plan marks node failed, downstream nodes cancel, evidence is retained.
- Post-completion verifier deny: do not release unsupported success text; return a partial/failure response with evidence-backed next step.
- Verifier unavailable: deterministic low-risk chains may be held for retry; medium or higher risk chains must not dispatch without verifier decision.

## Scope

First implementation scope:

- production task types currently handled by direct artifact generation
- chain-to-plan compilation
- high-level execution session/grants
- pre-dispatch and post-completion verifier seams
- approval-aware plan pause/resume
- admin/read APIs for chain state
- tests and manuals

Out of first implementation scope:

- visual workflow editor
- arbitrary user-authored workflows
- full n8n-compatible workflow import/export
- distributed Redis-style queue replacement
- generic LLM-generated workflows beyond explicit whitelist templates
