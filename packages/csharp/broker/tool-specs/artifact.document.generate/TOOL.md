# Artifact Document Generate

Generates and delivers a document artifact from an approved `doc_gen` high-level draft.

## Capability

- Tool ID: `artifact.document.generate`
- Capability ID: `artifact.document.generate`
- Route: `artifact_document_generate`
- Status: `beta`

## Payload Contract

Send JSON with `route` or `tool_name` set to `artifact_document_generate` and an `args` object containing:

- `draft`: high-level draft fields, including `channel`, `user_id`, `original_message`, and `task_type = doc_gen`
- `profile`: user profile fields, including `user_id`
- `draft.managed_paths`: optional workspace paths for traceability

The broker rejects payloads whose `route` or `tool_name` conflicts with the approved route.
