# Artifact System Scaffold Generate

Generates and delivers a packaged system scaffold from an approved `system_scaffold` high-level draft.

## Capability

- Tool ID: `artifact.system_scaffold.generate`
- Capability ID: `artifact.system_scaffold.generate`
- Route: `artifact_system_scaffold_generate`
- Status: `beta`

## Payload Contract

Send JSON with `route` or `tool_name` set to `artifact_system_scaffold_generate`.

`args` must include `draft` and `profile`. The draft must include `channel`, `user_id`, `original_message`, `task_type = system_scaffold`, and `managed_paths.project_root`. Include `draft.scaffold_spec` when the high-level requirements interview already produced one.
