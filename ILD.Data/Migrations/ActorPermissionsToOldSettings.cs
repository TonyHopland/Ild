namespace ILD.Data.Migrations;

/// <summary>
/// What the Down of DropOldActorSettings writes into the columns it brings back, from the permissions and scope that replaced them,
/// so reverting never widens what an actor may do: a grant is Control only when it acts and controls runs outright, Standard when it
/// acts outright and read only otherwise; a chat's level is the one its scope and control permission come to, and its controlled list
/// is its selected list. Plain SQL both Postgres and the test database run.
/// </summary>
public static class ActorPermissionsToOldSettings
{
    public const string Sql = @"
            UPDATE ""ExternalAgentGrants"" SET ""Scope"" = CASE
                WHEN ""Permissions_ActOnWorkItems"" = 'allow' AND ""Permissions_ControlRuns"" = 'allow' THEN 2
                WHEN ""Permissions_ActOnWorkItems"" = 'allow' THEN 0
                ELSE 1 END;

            UPDATE ""ChatSessions"" SET
                ""AllowCreateWorkItems"" = CASE WHEN ""Permissions_CreateWorkItems"" = 'allow' THEN TRUE ELSE FALSE END,
                ""ControlLevel"" = CASE
                    WHEN ""Permissions_ControlRuns"" = 'allow' AND ""Permissions_Scope"" = 'all' THEN 3
                    WHEN ""Permissions_ControlRuns"" = 'allow' AND ""Permissions_Scope"" = 'selected' THEN 2
                    ELSE 1 END;

            INSERT INTO ""ChatControlledWorkItems"" (""Id"", ""ChatSessionId"", ""WorkItemId"", ""AddedAt"")
            SELECT ""Id"", ""ChatSessionId"", ""WorkItemId"", ""AddedAt"" FROM ""ActorSelectedWorkItems"" WHERE ""ChatSessionId"" IS NOT NULL;
    ";
}
