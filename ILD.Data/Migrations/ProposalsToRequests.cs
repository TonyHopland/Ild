namespace ILD.Data.Migrations;

/// <summary>
/// What the MoveProposalsToRequests migration copies from the human input, global variable and loop template proposals
/// before dropping their tables (ADR-0048): every proposal becomes a request of its kind, a superseded one stale, a decided
/// one keeping its decider and what became of it. A proposal without a creator is left behind: it has no requester to read it.
/// </summary>
public static class ProposalsToRequests
{
    private const string Columns = @"INSERT INTO ""Requests"" (""Id"", ""Kind"", ""WorkItemId"", ""TargetKey"", ""Payload"", ""Snapshot"", ""RequesterKind"", ""RequesterId"",
                ""RequesterDetail"", ""State"", ""DecidedByKind"", ""DecidedBy"", ""DecidedAt"", ""Reason"", ""Outcome"", ""FailureMessage"", ""CreatedAt"", ""DecisionDeliveredAt"",
                ""RunNodeId"", ""ChatReplySequence"")";

    private const string State = @"CASE p.""Status"" WHEN 0 THEN 'pending' WHEN 1 THEN 'approved' WHEN 2 THEN 'rejected' ELSE 'stale' END";

    private const string RequesterKind = @"CASE WHEN p.""CreatedByLoopRunId"" IS NOT NULL THEN 'run' WHEN p.""CreatedByChatSessionId"" IS NOT NULL THEN 'chat' ELSE 'grant' END";

    private const string Requester = @"COALESCE(p.""CreatedByLoopRunId"", p.""CreatedByChatSessionId"", p.""CreatedByExternalGrantId"")";

    private const string Reason = @"CASE WHEN p.""Status"" = 4 THEN 'Superseded by a newer request.' ELSE p.""RejectionReason"" END";

    /// <summary>A timestamp as UTC text ending in Z: the offset a timestamptz is written with reads back as local time, which Npgsql will not compare against a timestamptz.</summary>
    public static string Utc(string column) => $"to_char({column} AT TIME ZONE 'UTC', 'YYYY-MM-DD\"T\"HH24:MI:SS.US\"Z\"')";

    public static readonly string Sql = @"
            " + Columns + @"
            SELECT p.""Id"", 'answerRun', p.""WorkItemId"", 'answerRun:' || p.""WorkItemId"",
                jsonb_build_object('runId', p.""RunId"", 'runNodeId', p.""RunNodeId"", 'output', p.""Output"", 'text', p.""Text"", 'rationale', p.""Rationale"")::text, NULL,
                " + RequesterKind + @", " + Requester + @", NULL,
                " + State + @",
                CASE WHEN p.""Status"" IN (1, 2) AND p.""DecidedBy"" IS NOT NULL THEN 'human' END,
                CASE WHEN p.""Status"" IN (1, 2) THEN p.""DecidedBy"" END,
                p.""DecidedAt"", " + Reason + @", NULL, NULL, p.""CreatedAt"", p.""DecisionDeliveredAt"", p.""RunNodeId"", NULL
            FROM ""HumanInputProposals"" p
            WHERE " + Requester + @" IS NOT NULL;

            " + Columns + @"
            SELECT p.""Id"", 'globalVariable', r.""WorkItemId"", 'globalVariable:' || p.""NormalizedName"",
                jsonb_build_object('name', p.""Name"", 'value', p.""Value"", 'rationale', p.""Rationale"")::text,
                jsonb_strip_nulls(jsonb_build_object('exists', p.""SnapshotUpdatedAt"" IS NOT NULL, 'value', g.""Value"", 'updatedAt', " + Utc(@"p.""SnapshotUpdatedAt""") + @"))::text,
                " + RequesterKind + @", " + Requester + @", NULL,
                " + State + @",
                NULL, NULL, p.""DecidedAt"", " + Reason + @", NULL, NULL, p.""CreatedAt"", p.""DecisionDeliveredAt"",
                p.""CreatedByRunNodeId"", p.""ChatReplySequence""
            FROM ""GlobalVariableProposals"" p
            LEFT JOIN ""GlobalVariables"" g ON g.""NormalizedName"" = p.""NormalizedName""
            LEFT JOIN ""LoopRuns"" r ON r.""Id"" = p.""CreatedByLoopRunId""
            WHERE " + Requester + @" IS NOT NULL;

            " + Columns + @"
            SELECT p.""Id"", 'loopTemplate', r.""WorkItemId"", 'loopTemplate:' || p.""LoopTemplateId"",
                jsonb_strip_nulls(jsonb_build_object('loopTemplateId', p.""LoopTemplateId"", 'baseVersion', p.""BaseVersion"", 'document', p.""Document"",
                    'edits', CASE WHEN p.""Edits"" IS NULL THEN NULL ELSE p.""Edits""::jsonb END, 'rationale', p.""Rationale""))::text,
                jsonb_build_object('version', p.""BaseVersion"")::text,
                " + RequesterKind + @", " + Requester + @", NULL,
                " + State + @",
                NULL, NULL, p.""DecidedAt"", " + Reason + @",
                CASE WHEN p.""Status"" = 1 AND p.""AppliedVersion"" IS NOT NULL
                    THEN 'version ' || p.""AppliedVersion"" || CASE WHEN p.""EditedBeforeSave"" THEN ', edited in the Loop Editor' ELSE '' END END,
                NULL, p.""CreatedAt"", p.""DecisionDeliveredAt"", p.""CreatedByRunNodeId"", p.""ChatReplySequence""
            FROM ""LoopTemplateProposals"" p
            LEFT JOIN ""LoopRuns"" r ON r.""Id"" = p.""CreatedByLoopRunId""
            WHERE " + Requester + @" IS NOT NULL;
    ";
}
