using ILD.Data.Entities;
using ILD.Data.Security;
using Microsoft.EntityFrameworkCore;

namespace ILD.Tests;

[Collection("SecretProtector")]
public sealed class AiSettingsEncryptionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Settings_are_encrypted_at_rest_and_older_plaintext_rows_still_read()
    {
        SecretProtector.Configure("a-strong-test-key");
        try
        {
            using var db = new TestDb();
            var provider = new AiProvider
            {
                Id = Guid.NewGuid(), Name = "p", Type = "codex", Config = "{\"a\":1}", Settings = "{\"a\":1}", Unconverted = "a",
            };
            var agent = new AiAgent
            {
                Id = Guid.NewGuid(), AiProviderId = provider.Id, Name = "a",
                Settings = "{\"b\":1}", Unconverted = "b",
                LegacyMcpServersJson = "{\"b\":1}", LegacyOpencodeConfigJson = "{\"c\":1}",
            };
            db.Context.Add(provider);
            db.Context.Add(agent);
            await db.Context.SaveChangesAsync(Ct);

            var stored = await db.Context.Database.SqlQueryRaw<string>(
                """
                SELECT "Config" AS "Value" FROM "AiProviders"
                UNION ALL SELECT "Settings" FROM "AiProviders"
                UNION ALL SELECT "Unconverted" FROM "AiProviders"
                UNION ALL SELECT "Settings" FROM "AiAgents"
                UNION ALL SELECT "Unconverted" FROM "AiAgents"
                UNION ALL SELECT "CustomMcpServersJson" FROM "AiAgents"
                UNION ALL SELECT "OpencodeConfigJson" FROM "AiAgents"
                """).ToListAsync(Ct);
            Assert.All(stored, value => Assert.StartsWith("enc.v1.", value));

            await db.Context.Database.ExecuteSqlRawAsync("""UPDATE "AiProviders" SET "Config" = '{{"old":true}}'""", Ct);
            db.Context.ChangeTracker.Clear();
            Assert.Equal("{\"old\":true}", (await db.Context.AiProviders.SingleAsync(Ct)).Config);
        }
        finally { SecretProtector.Configure(null); }
    }
}
