namespace ILD.Data.Migrations;

/// <summary>
/// What the AddRequests migration copies from the issue comment proposals before dropping their table (ADR-0048):
/// every proposal becomes a request of kind <c>issueComment</c>, a superseded one stale, a decided one keeping its decider.
/// </summary>
public static class IssueCommentProposalsToRequests
{
    public const string Sql = @"
            INSERT INTO ""Requests"" (""Id"", ""Kind"", ""WorkItemId"", ""TargetKey"", ""Payload"", ""Snapshot"", ""RequesterKind"", ""RequesterId"",
                ""RequesterDetail"", ""State"", ""DecidedByKind"", ""DecidedBy"", ""DecidedAt"", ""Reason"", ""Outcome"", ""FailureMessage"", ""CreatedAt"", ""DecisionDeliveredAt"")
            SELECT p.""Id"", 'issueComment', p.""WorkItemId"", 'issueComment:' || p.""WorkItemId"",
                jsonb_build_object('issueUrl', p.""IssueUrl"", 'body', p.""Body"")::text, NULL,
                CASE WHEN p.""CreatedByLoopRunId"" IS NOT NULL THEN 'run' WHEN p.""CreatedByChatSessionId"" IS NOT NULL THEN 'chat' ELSE 'grant' END,
                COALESCE(p.""CreatedByLoopRunId"", p.""CreatedByChatSessionId"", p.""CreatedByExternalGrantId""),
                NULL,
                CASE p.""Status"" WHEN 0 THEN 'pending' WHEN 1 THEN 'approved' WHEN 2 THEN 'rejected' ELSE 'stale' END,
                CASE WHEN p.""Status"" IN (1, 2) AND p.""DecidedBy"" IS NOT NULL THEN 'human' END,
                CASE WHEN p.""Status"" IN (1, 2) THEN p.""DecidedBy"" END,
                p.""DecidedAt"",
                CASE WHEN p.""Status"" = 4 THEN 'Superseded by a newer request.' ELSE p.""RejectionReason"" END,
                p.""PostedCommentUrl"", p.""FailureMessage"", p.""CreatedAt"", p.""DecisionDeliveredAt""
            FROM ""IssueCommentProposals"" p
            WHERE COALESCE(p.""CreatedByLoopRunId"", p.""CreatedByChatSessionId"", p.""CreatedByExternalGrantId"") IS NOT NULL;
    ";
}
