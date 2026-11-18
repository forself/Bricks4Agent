# Artifact Site Rebuild Generate

Generates and delivers a static site rebuild package from an approved `site_rebuild` high-level draft.

## Capability

- Tool ID: `artifact.site_rebuild.generate`
- Capability ID: `artifact.site_rebuild.generate`
- Route: `artifact_site_rebuild_generate`
- Status: `beta`

## Payload Contract

Send JSON with `route` or `tool_name` set to `artifact_site_rebuild_generate`.

`args` must include `draft` and `profile`. The draft must include `channel`, `user_id`, `original_message`, `task_type = site_rebuild`, and `managed_paths.project_root`. The original message must contain the public source URL because the existing high-level site rebuild service extracts it from the draft text.
