using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ILD.Core.Services.Implementations;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Tests.Integration;

public sealed class AgentTerminalApiTests(SharedApiFactory factory) : IClassFixture<SharedApiFactory>
{
    [Fact]
    public async Task An_act_refused_for_an_open_agent_terminal_is_a_409_with_its_own_code()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var runId = Guid.NewGuid();
        using var terminal = factory.Services.GetRequiredService<AgentTerminalHolds>().TryOpen(runId)!;

        var response = await client.PostAsync($"/api/v1/loopruns/{runId}/resume", null, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Equal(AgentTerminalOpenException.Code, body.GetProperty("code").GetString());
    }
}
