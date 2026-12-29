using ILD.Core.Services.Interfaces;
using ILD.Data.Stores.Interfaces;
using ILD.McpServer;

namespace ILD.Api.Mcp;

public static class OperatorInstructionsSettings
{
    public static async Task<OperatorInstructions> ReadOperatorInstructionsAsync(this IAppSettingStore store, CancellationToken ct)
        => new(
            (await store.GetByKeyAsync(AppSettingKeys.AgentInstructionsCreateWorkItem, ct))?.Value,
            (await store.GetByKeyAsync(AppSettingKeys.AgentInstructionsUpdateWorkItem, ct))?.Value,
            (await store.GetByKeyAsync(AppSettingKeys.AgentInstructionsComment, ct))?.Value);
}
