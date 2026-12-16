namespace ILD.Data.Migrations;

/// <summary>
/// What the AddActorPermissions migration writes into the new columns from the chat control level, the allow-create flag, the grant
/// scope and the controlled list, before the next migration drops them (ADR-0047, ADR-0050). Every chat acts on work items; a
/// level only decides control, answering and scope; a grant's scope decides all of its permissions (Full asks to control and answer); an existing schedule keeps
/// what its chats had, which is acting and creating with the rest asked (its chats ran at level 1, which asks); a level the migration does not know asks too. Plain SQL both Postgres and the test database run.
/// </summary>
public static class ActorPermissionsFromOldSettings
{
    public const string Sql = @"
            UPDATE ""ChatSessions"" SET
                ""Permissions_ActOnWorkItems"" = 'allow',
                ""Permissions_CreateWorkItems"" = CASE WHEN ""AllowCreateWorkItems"" THEN 'allow' ELSE 'off' END,
                ""Permissions_ControlRuns"" = CASE ""ControlLevel"" WHEN 2 THEN 'allow' WHEN 3 THEN 'allow' ELSE 'ask' END,
                ""Permissions_AnswerRuns"" = CASE ""ControlLevel"" WHEN 2 THEN 'allow' WHEN 3 THEN 'allow' ELSE 'ask' END,
                ""Permissions_ChangeGlobalVariables"" = 'ask',
                ""Permissions_ChangeLoopTemplates"" = 'ask',
                ""Permissions_Scope"" = CASE ""ControlLevel"" WHEN 2 THEN 'selected' WHEN 3 THEN 'all' ELSE 'own' END;

            UPDATE ""ExternalAgentGrants"" SET
                ""Permissions_ActOnWorkItems"" = CASE ""Scope"" WHEN 1 THEN 'off' ELSE 'allow' END,
                ""Permissions_CreateWorkItems"" = CASE ""Scope"" WHEN 1 THEN 'off' ELSE 'allow' END,
                ""Permissions_ControlRuns"" = CASE ""Scope"" WHEN 1 THEN 'off' WHEN 2 THEN 'allow' ELSE 'ask' END,
                ""Permissions_AnswerRuns"" = CASE ""Scope"" WHEN 1 THEN 'off' WHEN 2 THEN 'allow' ELSE 'ask' END,
                ""Permissions_ChangeGlobalVariables"" = CASE ""Scope"" WHEN 1 THEN 'off' ELSE 'ask' END,
                ""Permissions_ChangeLoopTemplates"" = CASE ""Scope"" WHEN 1 THEN 'off' ELSE 'ask' END,
                ""Permissions_Scope"" = CASE ""Scope"" WHEN 2 THEN 'all' ELSE 'own' END;

            UPDATE ""ChatSchedules"" SET
                ""Permissions_ActOnWorkItems"" = 'allow',
                ""Permissions_CreateWorkItems"" = 'allow',
                ""Permissions_ControlRuns"" = 'ask',
                ""Permissions_AnswerRuns"" = 'ask',
                ""Permissions_ChangeGlobalVariables"" = 'ask',
                ""Permissions_ChangeLoopTemplates"" = 'ask',
                ""Permissions_Scope"" = 'own';

            INSERT INTO ""ActorSelectedWorkItems"" (""Id"", ""ChatSessionId"", ""ExternalAgentGrantId"", ""WorkItemId"", ""AddedAt"")
            SELECT ""Id"", ""ChatSessionId"", NULL, ""WorkItemId"", ""AddedAt"" FROM ""ChatControlledWorkItems"";
    ";
}
