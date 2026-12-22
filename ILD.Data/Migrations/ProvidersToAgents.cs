namespace ILD.Data.Migrations;

/// <summary>
/// What the AddAiAgents migration copies into the new tables (ADR-0054): every provider gets one agent with its id, name,
/// tags and default mark, and no settings of its own. The id is kept because work item overrides, stored in the WorkItem
/// Server's own database, and chats name what they run on by it. Exactly one agent comes out as the default: the oldest
/// marked provider's, or the oldest provider's when none was marked.
/// </summary>
public static class ProvidersToAgents
{
    public const string Sql = @"
            INSERT INTO ""AiAgents"" (""Id"", ""AiProviderId"", ""Name"", ""IsDefault"", ""CreatedAt"", ""UpdatedAt"")
            SELECT p.""Id"", p.""Id"", p.""Name"",
                p.""Id"" = (SELECT d.""Id"" FROM ""AiProviders"" d ORDER BY d.""IsDefault"" DESC, d.""CreatedAt"", d.""Id"" LIMIT 1),
                p.""CreatedAt"", p.""UpdatedAt""
            FROM ""AiProviders"" p;

            INSERT INTO ""AiAgentTags"" (""Id"", ""AiAgentId"", ""Name"", ""NormalizedName"", ""CreatedAt"")
            SELECT t.""Id"", t.""AiProviderId"", t.""Name"", t.""NormalizedName"", t.""CreatedAt""
            FROM ""AiProviderTags"" t;";
}
