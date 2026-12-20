# ADR-0053: PR images are hosted by the provider, never committed

An agent often has visual evidence that helps a reviewer (a screenshot of a new screen, a before/after, proof that a fix works, a chart), and the pull request could only carry text. The images a run uploads to its work item ([ADR-0044](0044-run-agents-may-write-attachments-and-ild-records-who-uploaded-them.md)) are served by ILD behind ILD's auth, so the provider cannot render them, and committing them to the repository or a branch would pollute it.

## Decision

- **The provider hosts the images; no file is added to the repository or to any branch.** Where a provider cannot host an image, the report goes out without it and a warning says so. An orphan assets branch is not a fallback.
- **One provider-neutral queued write.** `publish_pr_artifact(workItemId, name, markdown)` (run-only, like the attachments) queues a `PrQueuedWrite` of kind `artifact` (name in `targetId`, Markdown in `body`) through the same queue, `prComments` ask/allow handling, `list_queued_pr_writes` and `withdraw_pr_write` as `comment_on_pr`. The same name from the same caller replaces its pending report; different names are different reports.
- **References are checked when queued.** Each `/api/v1/workitems/{id}/attachments/{guid}` in the Markdown must be an attachment of the run's own work item and a png, jpeg, gif or webp. A text-only report is fine.
- **The PR node hosts and publishes.** It reads the bytes from the WorkItem Server and calls `IRemoteGitProviderAdapter.PublishPullRequestArtifactAsync`, which uploads each image, rewrites the references to the hosted URLs and publishes the report, stamped with the run's marker.
  - **GitHub:** `uploads.github.com/user-attachments/assets` for images, `PUT /pulls/{n}/artifacts/{name}` (`X-GitHub-Api-Version: 2026-03-10`, `commit_oid` the pushed head) for the report, and always a comment with the same report, because the Artifacts tab is an opt-in preview. GitHub Enterprise Server has neither, so it gets the comment without images.
  - **Azure DevOps:** pull request attachments, and the report as a comment thread. **Forgejo/Gitea:** issue assets of the pull request, and the report as a comment. Each re-publish posts a new comment.
- **It never fails a run or the PR node.** A refused artifact leaves the comment, an image that cannot be uploaded leaves the text, a 429 is retried after its `Retry-After` (at most 30 s, three attempts), and each shortfall is recorded on the run as a `PrArtifactWarning` event.

## Consequences

GitHub user-attachments have no delete API, so uploaded images outlive the pull request; Azure DevOps and Forgejo assets go with it. The user-attachments endpoint is not in GitHub's REST docs (GitHub's own `gh-pr-artifact` uses it), so it may change; the per-file `attachment-uploads` reservation that Actions and installation tokens need is not implemented.
