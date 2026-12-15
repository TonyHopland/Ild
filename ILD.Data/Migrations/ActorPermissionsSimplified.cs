namespace ILD.Data.Migrations;

/// <summary>
/// What the SimplifyPermissions migration writes between the six actor permissions and the three that replace them (ADR-0051).
/// Edit is the old act on work items for scope own; with any other scope it is ask unless act was off, since act only ever let an
/// actor edit the items it had created and Edit reaches every item in its scope. Manage runs is the least of the old act, control and answer (off below ask below allow), so
/// nothing is widened; a schedule that still holds exactly what the first migration wrote (act allow, control off, answer off) gets ask.
/// The new values are written into the two columns the migration then renames, ControlRuns to ManageRuns and ChangeLoopTemplates to
/// EditWorkItems, while the old ones are still there to read. Create and scope are kept. Plain SQL both Postgres and the test database run.
/// </summary>
public static class ActorPermissionsSimplified
{
    private const string Least = @"CASE
                    WHEN 'off' IN (""Permissions_ActOnWorkItems"", ""Permissions_ControlRuns"", ""Permissions_AnswerRuns"") THEN 'off'
                    WHEN 'ask' IN (""Permissions_ActOnWorkItems"", ""Permissions_ControlRuns"", ""Permissions_AnswerRuns"") THEN 'ask'
                    ELSE 'allow' END";

    private const string Edit = @"CASE
                    WHEN ""Permissions_ActOnWorkItems"" = 'off' OR ""Permissions_Scope"" = 'own' THEN ""Permissions_ActOnWorkItems""
                    ELSE 'ask' END";

    public const string UpSql = @"
            UPDATE ""ChatSessions"" SET
                ""Permissions_ChangeLoopTemplates"" = " + Edit + @",
                ""Permissions_ControlRuns"" = " + Least + @";

            UPDATE ""ExternalAgentGrants"" SET
                ""Permissions_ChangeLoopTemplates"" = " + Edit + @",
                ""Permissions_ControlRuns"" = " + Least + @";

            UPDATE ""ChatSchedules"" SET
                ""Permissions_ChangeLoopTemplates"" = " + Edit + @",
                ""Permissions_ControlRuns"" = CASE
                    WHEN ""Permissions_ActOnWorkItems"" = 'allow' AND ""Permissions_ControlRuns"" = 'off' AND ""Permissions_AnswerRuns"" = 'off' THEN 'ask'
                    ELSE " + Least + @" END;
    ";

    private const string LeastOfEditAndManage = @"CASE
                    WHEN 'off' IN (""Permissions_ChangeLoopTemplates"", ""Permissions_ControlRuns"") THEN 'off'
                    WHEN 'ask' IN (""Permissions_ChangeLoopTemplates"", ""Permissions_ControlRuns"") THEN 'ask'
                    ELSE 'allow' END";

    /// <summary>
    /// Down, once the old columns are back and the two renamed ones hold edit and manage: act is the least of edit and manage, control and
    /// answer are manage, and a variable or template change asks, as it always does now. Nothing is widened. Written in one statement,
    /// which reads every old value before it writes any.
    /// </summary>
    public const string DownSql = @"
            UPDATE ""ChatSessions"" SET
                ""Permissions_ActOnWorkItems"" = " + LeastOfEditAndManage + @",
                ""Permissions_AnswerRuns"" = ""Permissions_ControlRuns"",
                ""Permissions_ChangeGlobalVariables"" = 'ask',
                ""Permissions_ChangeLoopTemplates"" = 'ask';

            UPDATE ""ExternalAgentGrants"" SET
                ""Permissions_ActOnWorkItems"" = " + LeastOfEditAndManage + @",
                ""Permissions_AnswerRuns"" = ""Permissions_ControlRuns"",
                ""Permissions_ChangeGlobalVariables"" = 'ask',
                ""Permissions_ChangeLoopTemplates"" = 'ask';

            UPDATE ""ChatSchedules"" SET
                ""Permissions_ActOnWorkItems"" = " + LeastOfEditAndManage + @",
                ""Permissions_AnswerRuns"" = ""Permissions_ControlRuns"",
                ""Permissions_ChangeGlobalVariables"" = 'ask',
                ""Permissions_ChangeLoopTemplates"" = 'ask';
    ";
}
