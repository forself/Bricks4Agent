# Bricks4Agent Documentation Map

Date: 2026-11-18
Status: current documentation index
Encoding: UTF-8

This folder contains current manuals, architecture reports, design records, implementation plans, historical snapshots, and screenshots. The canonical architecture is broker-centered governed AI operations, with the live LINE path:

```text
line-worker -> broker high-level coordinator
```

`agent --line-listen` is legacy/development-only.

## Latest System Manual

- [115 年系統手冊](manuals/115年/Bricks4Agent-115年系統手冊.docx) — latest system manual on `main`, updated 2026-11-18. Historical verification counts in the document must be checked against current test results.
- [2026-11-18 整合測試交付](testing/2026-11-18/README.md) — test manual, test report, initial failures, fixes, retests, browser screenshots and retained TRX evidence.

## Current Reading Order

1. [Current User Manual](manuals/current-user-manual.zh-TW.md)
2. [Current Technical Manual](manuals/current-technical-manual.zh-TW.md)
3. [Atomic Task Chain Runtime](manuals/atomic-task-chain-runtime.zh-TW.md)
4. [Current Architecture And Progress](reports/CurrentArchitectureAndProgress-2026-06-13.md)
5. [Agent Container Runbook](manuals/agent-container-runbook.md)
6. [LINE Sidecar Runbook](manuals/line-sidecar-runbook.zh-TW.md)
7. [Security Review Checklist](security/SecurityReviewChecklist.md)

## Document Status

| Area | Status | Notes |
| --- | --- | --- |
| `manuals/current-user-manual.zh-TW.md` | Current | Operator and user manual for LINE, Portal, local admin, artifacts, and validation. |
| `manuals/current-technical-manual.zh-TW.md` | Current | Main technical manual for architecture, broker services, API surface, runtime, and tests. |
| `manuals/atomic-task-chain-runtime.zh-TW.md` | Current | Runtime/API manual for production confirmations entering atomic task chains before side effects. |
| `manuals/graphify-dev-assistant.zh-TW.md` | Current pilot | Developer-only code graph assistant. Not a broker runtime service. |
| `reports/CurrentArchitectureAndProgress-2026-06-13.md` | Current report | Supersedes the 2026-03-26 report and includes the 2026-07-01 atomic task-chain addendum. |
| `designs/` | Design records | Some files are implemented records, some are forward-looking designs. Check each file status. |
| `superpowers/specs/` and `superpowers/plans/` | Historical/implementation records | Keep for traceability. They are not the primary source for current architecture unless referenced by current manuals. |
| `0326/` and `0329/` | Snapshots | Historical inventories. `docs/0326/` and part of `docs/0329/` are gitignored snapshots and are not canonical truth. |
| `manuals/screenshots/` | Binary artifacts | UI screenshot evidence. Do not rewrite as text. |

## Current Architecture Notes

- Broker is the control plane, not an autonomous planner.
- The high-level model proposes intent; broker validation, policy, approval, audit, plan execution, and dispatcher boundaries decide what can happen.
- Local production confirmations for `doc_gen`, `code_gen`, Legacy `system_scaffold`, and `site_rebuild` now pass through the atomic task-chain boundary before task/plan/handoff persistence and side effects. Governed `system_scaffold` continues through `GovernedGenerationLauncher` and the isolated generation worker; only Legacy scaffolds use the local atomic artifact route.
- Runtime state is stored through BaseOrm-backed SQLite models, especially `SharedContextEntry`, `Plan`, `PlanNode`, `PlanEdge`, `ExecutionRequest`, `ApprovalRequest`, and atomic task-chain records.
- Local admin is a localhost operator boundary with named sessions and route permissions. Atomic chain reads require `system.monitor.read` or `audit.read`.
- Graphify is a local developer assistant only. It does not change broker capabilities, audit, execution, or RAG behavior.

## Encoding Policy

All text documents in `docs/` must remain valid UTF-8. If a document is valid UTF-8 but the actual text is mojibake, replace the whole document instead of patching around corrupted fragments.

Recommended check:

```powershell
$utf8 = [System.Text.UTF8Encoding]::new($false, $true)
Get-ChildItem docs -Recurse -File |
  Where-Object { $_.Extension -in '.md', '.txt', '.json' } |
  ForEach-Object {
    try { [void]$utf8.GetString([System.IO.File]::ReadAllBytes($_.FullName)) }
    catch { throw "Invalid UTF-8: $($_.FullName)" }
  }
```

Terminal output can display CJK text incorrectly even when the file is valid UTF-8. When in doubt, verify by strict UTF-8 decode and by checking actual code points before deleting a document.
