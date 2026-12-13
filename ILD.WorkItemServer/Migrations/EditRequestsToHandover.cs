namespace ILD.WorkItemServer.Migrations;

/// <summary>
/// What the HandOverEditRequests migration copies from the old edit proposal table before dropping it (ADR-0048): every
/// row, whatever its status, for Ild to take over as a request. The work item is named by its public id. A row none of
/// whose creator columns is set has nobody to be told and is not copied.
/// </summary>
public static class EditRequestsToHandover
{
    public const string Sql = @"
            INSERT INTO ""EditRequestHandover"" (""Id"", ""WorkItemId"", ""State"", ""Payload"", ""Snapshot"", ""RequesterKind"", ""RequesterId"",
                ""RunNodeId"", ""ChatReplySequence"", ""Reason"", ""CreatedAt"", ""DecidedAt"", ""DecisionDeliveredAt"")
            SELECT p.""Id"", w.""Id"",
                CASE p.""Status"" WHEN 0 THEN 'pending' WHEN 1 THEN 'approved' WHEN 2 THEN 'rejected' ELSE 'stale' END,
                jsonb_strip_nulls(jsonb_build_object(
                    'title', p.""ProposedTitle"", 'description', p.""ProposedDescription"", 'tags', p.""ProposedTagsJson""::jsonb,
                    'branchNameOverride', p.""ProposedBranchNameOverride"", 'baseBranchOverride', p.""ProposedBaseBranchOverride"",
                    'useExistingBranch', p.""ProposedUseExistingBranch"", 'linkedIssueUrl', p.""ProposedLinkedIssueUrl"",
                    'addDependencies', p.""ProposedAddDependenciesJson""::jsonb, 'removeDependencies', p.""ProposedRemoveDependenciesJson""::jsonb,
                    'rationale', p.""Rationale""))::text,
                jsonb_build_object(
                    'title', p.""SnapshotTitle"", 'description', p.""SnapshotDescription"", 'tags', p.""SnapshotTagsJson""::jsonb,
                    'branchNameOverride', p.""SnapshotBranchNameOverride"", 'baseBranchOverride', p.""SnapshotBaseBranchOverride"",
                    'useExistingBranch', p.""SnapshotUseExistingBranch"", 'linkedIssueUrl', p.""SnapshotLinkedIssueUrl"",
                    'dependencies', p.""SnapshotDependenciesJson""::jsonb)::text,
                CASE WHEN p.""CreatedByLoopRunId"" IS NOT NULL THEN 'run' WHEN p.""CreatedByChatSessionId"" IS NOT NULL THEN 'chat' ELSE 'grant' END,
                COALESCE(p.""CreatedByLoopRunId"", p.""CreatedByChatSessionId"", p.""CreatedByExternalGrantId""),
                p.""CreatedByRunNodeId"", p.""ChatReplySequence"", p.""RejectionReason"", p.""CreatedAt"", p.""DecidedAt"", p.""DecisionDeliveredAt""
            FROM ""WorkItemEditProposals"" p
            JOIN ""WorkItems"" w ON w.""InternalId"" = p.""WorkItemId""
            WHERE COALESCE(p.""CreatedByLoopRunId"", p.""CreatedByChatSessionId"", p.""CreatedByExternalGrantId"") IS NOT NULL;
    ";
}
