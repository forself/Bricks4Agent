# Artifact Code Generate

Generates and delivers a code artifact from an approved `code_gen` high-level draft.

## Capability

- Tool ID: `artifact.code.generate`
- Capability ID: `artifact.code.generate`
- Route: `artifact_code_generate`
- Status: `beta`

## Payload Contract

Send JSON with `route` or `tool_name` set to `artifact_code_generate` and `args.draft`, `args.profile`, and optional `args.related_task_id`.

`args.draft.managed_paths.project_root` is required so the existing high-level code artifact service can write the generated project into the governed user workspace.
