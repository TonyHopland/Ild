# ADR-0044: Run agents may write attachments; ILD records who uploaded them

An agent had no way to show a human a screenshot that proves a fix or a design it suggests: attachments were the human's, and the agent surface only read them. A run agent can now attach a file to its work item and refer to it in its reply, so the image shows inline in the Action conversation.

## Decision

- **Only a run writes.** `POST api/v1/agent/workitems/{id}/attachments` and `DELETE api/v1/agent/workitems/{id}/attachments/{attachmentId}` answer 403 unless the token names a run. A chat, an external-agent grant and a user are refused whatever the MCP server lists. The run's reach is the usual one: its own work item and the items it created. Upload takes the same form, the same limits and the same 400s as the human route, and the item's history names the run's agent as the actor.
- **Ownership is recorded on ILD, not on the WorkItem Server.** The server's contract carries nothing Ild-specific ([ADR-0025](0025-workitem-server-contract-is-tracker-mappable.md)), so `AgentAttachments` (on the ILD instance) holds the attachment id, the work item id and the run that uploaded it. The run is not a foreign key: runs are purged by retention and the record outlives them.
- **"Own" means any run, not only the uploading one.** A run may delete any attachment ILD recorded as agent-uploaded on an item it reaches, so a re-run replaces a stale screenshot left by an earlier run instead of filling the item's total size limit. An attachment with no record, which is every one a human uploaded, is refused with 403 and says so.
- **The record goes with the attachment.** Deleting the attachment, by an agent or a human, and deleting the work item remove it. A record whose attachment is gone by some other route is harmless: it is only ever matched against the item's real attachments.
- **The agent is told what it may delete.** `GET api/v1/agent/workitems/{id}` marks each attachment `uploadedByAgent`; a human's view of an item carries `agentUploadedAttachmentIds`, and the attachment list marks those files.
- **The MCP tools read the agent's disk, so they are run-only.** `upload_workitem_attachment` takes a path on the machine the stdio MCP server runs on, which is the agent's, and `delete_workitem_attachment` removes one. They are listed only when the server serves a run (`ILD_LOOP_RUN_ID` is set): never to a chat, and never on the HTTP MCP endpoint of an external-agent grant, where a path would be read from the ILD server's own disk. `get_workitem_attachment` stays on every surface it was on.
- **Inline images use the human download route.** The upload tool returns `![name](/api/v1/workitems/{id}/attachments/{attachmentId})`. The frontend recognises that reference in rendered Markdown, fetches the bytes through the API client with the token, shows an image content type from an object URL (an SVG from a `data:` URL, which has no access to ILD's storage) and anything else as unavailable, and never opens a blob as a document on ILD's origin.

## Amends

[ADR-0037](0037-external-agents-use-expiring-revocable-grants.md): a grant still only reads attachments, for the items its scope reaches; the write routes and tools are a run's alone.
