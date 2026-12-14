namespace ILD.Data.Migrations;

/// <summary>
/// What the Down of DropOldActorSettings writes into the columns it brings back, from the permissions and scope that replaced them,
/// so reverting never widens what an actor may do. A grant is Control only when it acts and controls runs outright on every item
/// (scope all), Standard when it acts outright on the items it created (scope own), and read only otherwise, since Standard never
/// edited another item directly. A chat's level is 3 or 2 only when it acts and controls runs outright on every item or on its
/// selected list, else 1; a chat above level 1 gets its selected list as its controlled list. Plain SQL both Postgres and the
/// test database run.
/// </summary>
public static class ActorPermissionsToOldSettings
{
    public const string Sql = @"
            UPDATE ""ExternalAgentGrants"" SET ""Scope"" = CASE
                WHEN ""Permissions_ActOnWorkItems"" = 'allow' AND ""Permissions_ControlRuns"" = 'allow' AND ""Permissions_Scope"" = 'all' THEN 2
                WHEN ""Permissions_ActOnWorkItems"" = 'allow' AND ""Permissions_Scope"" = 'own' THEN 0
                ELSE 1 END;

            UPDATE ""ChatSessions"" SET
                ""AllowCreateWorkItems"" = CASE WHEN ""Permissions_CreateWorkItems"" = 'allow' THEN TRUE ELSE FALSE END,
                ""ControlLevel"" = CASE
                    WHEN ""Permissions_ActOnWorkItems"" = 'allow' AND ""Permissions_ControlRuns"" = 'allow' AND ""Permissions_Scope"" = 'all' THEN 3
                    WHEN ""Permissions_ActOnWorkItems"" = 'allow' AND ""Permissions_ControlRuns"" = 'allow' AND ""Permissions_Scope"" = 'selected' THEN 2
                    ELSE 1 END;

            INSERT INTO ""ChatControlledWorkItems"" (""Id"", ""ChatSessionId"", ""WorkItemId"", ""AddedAt"")
            SELECT i.""Id"", i.""ChatSessionId"", i.""WorkItemId"", i.""AddedAt"" FROM ""ActorSelectedWorkItems"" i
            JOIN ""ChatSessions"" c ON c.""Id"" = i.""ChatSessionId"" WHERE c.""ControlLevel"" > 1;
    ";
}
