using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Tests.Integration;

/// <summary>Moving an agent between providers, deleting agents and empty providers, and the chats that outlive their agent.</summary>
public sealed class AiAgentMoveAndDeleteApiTests : IAsyncDisposable
{
    private ChatScheduleTestHost _host = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private async Task StartAsync()
    {
        _host = await ChatScheduleTestHost.StartAsync("2026-01-01T10:00:00Z");
        _host.Adapter.Traits = AgentAdapterTraits.None with { SupportsSessionResume = true };
    }

    private async Task<Guid> CreateProviderAsync(string name, object? extra = null)
    {
        var body = JsonSerializer.SerializeToNode(extra ?? new { })!.AsObject();
        body["name"] = name;
        body["type"] ??= "claude-code";
        var response = await _host.Client.PostAsJsonAsync("/api/v1/aiproviders", body, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
    }

    private async Task<JsonElement> AgentAsync(Guid id)
        => await _host.Client.GetFromJsonAsync<JsonElement>($"/api/v1/aiagents/{id}", Ct);

    private async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        var response = await _host.Client.SendAsync(request, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private Task<(HttpStatusCode Status, JsonElement Body)> DeleteAgentAsync(Guid id) => SendAsync(HttpMethod.Delete, $"/api/v1/aiagents/{id}");

    private Task<(HttpStatusCode Status, JsonElement Body)> DeleteProviderAsync(Guid id) => SendAsync(HttpMethod.Delete, $"/api/v1/aiproviders/{id}");

    private static List<string> Strings(JsonElement body, string property)
        => body.GetProperty(property).EnumerateArray().Select(e => e.GetString()!).ToList();

    private async Task<Guid> StartChatAsync(Guid agentId)
    {
        var (status, chat) = await SendAsync(HttpMethod.Post, "/api/v1/chat", new { aiProviderId = agentId.ToString() });
        Assert.Equal(HttpStatusCode.OK, status);
        return chat.GetProperty("id").GetGuid();
    }

    private Task<(HttpStatusCode Status, JsonElement Body)> SayAsync(Guid chatId, string content)
        => SendAsync(HttpMethod.Post, $"/api/v1/chat/{chatId}/messages", new { content });

    [Fact]
    public async Task A_moved_agent_keeps_who_it_is_and_lists_what_it_cannot_keep()
    {
        await StartAsync();
        var source = await CreateProviderAsync("Source", new
        {
            apiKey = "source-token",
            parallelism = 2,
            settings = """{"mcpServers":{"docs":{"command":"docs-mcp"}}}""",
            tags = new[] { "Fast" },
            isDefault = true,
        });
        var target = await CreateProviderAsync("Target", new { apiKey = "target-token", extraArgs = "--effort high" });
        var rule = await SendAsync(HttpMethod.Post, "/api/v1/network/entries", new { host = "api.example.com", listKind = "Whitelist", aiProviderId = source });
        Assert.True(rule.Status is HttpStatusCode.OK or HttpStatusCode.Created, rule.Body.ToString());
        await SendAsync(HttpMethod.Put, $"/api/v1/aiagents/{source}", new { name = "Source", tags = new[] { "Fast" }, parallelism = 1 });

        var (previewStatus, preview) = await SendAsync(HttpMethod.Post, $"/api/v1/aiagents/{source}/move/preview", new { targetProviderId = target });
        Assert.Equal(HttpStatusCode.OK, previewStatus);
        var changes = Strings(preview, "changes");
        Assert.Equal(
            [
                "CLI argument added: --effort high",
                "Sign-in: the stored token of 'Target' is used",
                "Shared parallel limit: 2 → unlimited",
                "Network rule no longer applies: allow api.example.com",
            ],
            changes);
        Assert.DoesNotContain("target-token", preview.ToString());
        Assert.DoesNotContain("source-token", preview.ToString());

        var (staleStatus, stale) = await SendAsync(HttpMethod.Post, $"/api/v1/aiagents/{source}/move", new { targetProviderId = target, changes = Array.Empty<string>() });
        Assert.Equal(HttpStatusCode.Conflict, staleStatus);
        Assert.Equal(changes, Strings(stale, "changes"));

        var (status, _) = await SendAsync(HttpMethod.Post, $"/api/v1/aiagents/{source}/move", new { targetProviderId = target, changes });
        Assert.Equal(HttpStatusCode.OK, status);

        var moved = await AgentAsync(source);
        Assert.Equal(target, moved.GetProperty("aiProviderId").GetGuid());
        Assert.Equal("Source", moved.GetProperty("name").GetString());
        Assert.True(moved.GetProperty("isDefault").GetBoolean());
        Assert.Equal(1, moved.GetProperty("parallelism").GetInt32());
        Assert.Equal(["Fast"], Strings(moved, "tags"));
        Assert.Equal("""{"mcpServers":{"docs":{"command":"docs-mcp"}}}""", moved.GetProperty("settings").GetString());
    }

    [Fact]
    public async Task A_move_to_another_type_is_refused()
    {
        await StartAsync();
        var source = await CreateProviderAsync("Source");
        var other = await CreateProviderAsync("Other", new { type = "opencode", baseUrl = "https://llm.example.com", model = "m" });

        var (status, body) = await SendAsync(HttpMethod.Post, $"/api/v1/aiagents/{source}/move/preview", new { targetProviderId = other });
        var (moveStatus, _) = await SendAsync(HttpMethod.Post, $"/api/v1/aiagents/{source}/move", new { targetProviderId = other });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("same type", body.GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, moveStatus);
        Assert.Equal(source, (await AgentAsync(source)).GetProperty("aiProviderId").GetGuid());
    }

    [Fact]
    public async Task The_default_agent_and_an_agent_a_chat_turn_runs_on_are_not_deleted()
    {
        await StartAsync();
        var keeper = await CreateProviderAsync("Keeper", new { isDefault = true });
        var busy = await CreateProviderAsync("Busy");

        var (defaultStatus, refusal) = await DeleteAgentAsync(keeper);
        Assert.Equal(HttpStatusCode.Conflict, defaultStatus);
        Assert.Equal("Choose another default first.", refusal.GetProperty("error").GetString());

        _host.Adapter.Behaviour = ScriptedChatAdapter.Mode.Hang;
        var chat = await StartChatAsync(busy);
        await SayAsync(chat, "hello");
        await ChatScheduleTestHost.EventuallyAsync(() => Task.FromResult(_host.Adapter.ChatTurns == 1), "the turn to start");

        Assert.True((await AgentAsync(busy)).GetProperty("inUse").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await DeleteAgentAsync(busy)).Status);
        // Moved away mid-turn, its old provider has no agent left but is still in use by the turn.
        var spare = await CreateProviderAsync("Spare");
        var (_, preview) = await SendAsync(HttpMethod.Post, $"/api/v1/aiagents/{busy}/move/preview", new { targetProviderId = spare });
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, $"/api/v1/aiagents/{busy}/move",
            new { targetProviderId = spare, changes = Strings(preview, "changes") })).Status);
        var (heldStatus, held) = await DeleteProviderAsync(busy);
        Assert.Equal(HttpStatusCode.Conflict, heldStatus);
        Assert.DoesNotContain("agents", held.GetProperty("error").GetString());

        _host.Adapter.ReleaseHung();
        await _host.ChatIdleAsync(chat);
        Assert.Equal(HttpStatusCode.NoContent, (await DeleteAgentAsync(busy)).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await DeleteProviderAsync(busy)).Status);
    }

    [Fact]
    public async Task Only_a_provider_without_agents_is_deleted_and_its_rules_go_while_its_log_stays()
    {
        await StartAsync();
        await CreateProviderAsync("Keeper", new { isDefault = true });
        var provider = await CreateProviderAsync("Gone", new { apiKey = "token" });
        await SendAsync(HttpMethod.Post, "/api/v1/network/entries", new { host = "api.example.com", listKind = "Whitelist", aiProviderId = provider });
        await _host.WithDbAsync(async db =>
        {
            db.NetworkLogEntries.Add(new NetworkLogEntry
            {
                Id = Guid.NewGuid(), Host = "api.example.com", Port = 443, Timestamp = DateTime.UtcNow,
                Decision = NetworkDecision.Allowed, AiProviderId = provider,
            });
            return await db.SaveChangesAsync(Ct);
        });

        var (withAgents, refusal) = await DeleteProviderAsync(provider);
        Assert.Equal(HttpStatusCode.Conflict, withAgents);
        Assert.Equal("Move or delete its agents first.", refusal.GetProperty("error").GetString());

        Assert.Equal(HttpStatusCode.NoContent, (await DeleteAgentAsync(provider)).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await DeleteProviderAsync(provider)).Status);

        Assert.Equal(0, await _host.WithDbAsync(db => db.AiProviders.CountAsync(p => p.Id == provider, Ct)));
        Assert.Equal(0, await _host.WithDbAsync(db => db.NetworkPolicyEntries.CountAsync(Ct)));
        Assert.Equal(1, await _host.WithDbAsync(db => db.NetworkLogEntries.CountAsync(l => l.AiProviderId == provider, Ct)));
    }

    [Fact]
    public async Task An_old_chat_of_a_deleted_agent_is_read_takes_no_message_and_can_be_carried_on()
    {
        await StartAsync();
        var keeper = await CreateProviderAsync("Keeper", new { isDefault = true });
        var gone = await CreateProviderAsync("Gone");
        var other = await CreateProviderAsync("Other", new { type = "opencode", baseUrl = "https://llm.example.com", model = "m" });
        var chat = await StartChatAsync(gone);
        await SayAsync(chat, "hello");
        await ChatScheduleTestHost.EventuallyAsync(async () => (await _host.ChatAsync(chat)).GetProperty("messages").GetArrayLength() == 2, "the reply");
        await _host.ChatIdleAsync(chat);
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(HttpMethod.Put, $"/api/v1/chat/{chat}/agent", new { aiAgentId = keeper })).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await DeleteAgentAsync(gone)).Status);
        await _host.WithDbAsync(async db =>
        {
            db.ChatWakeUps.Add(new ChatWakeUp { Id = Guid.NewGuid(), ChatSessionId = chat, WorkItemId = "1", CreatedAt = DateTime.UtcNow });
            return await db.SaveChangesAsync(Ct);
        });

        var view = await _host.ChatAsync(chat);
        Assert.True(view.GetProperty("agentMissing").GetBoolean());
        Assert.True(view.GetProperty("agentReplaceable").GetBoolean());
        var (status, refusal) = await SayAsync(chat, "still there?");
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("agent-missing", refusal.GetProperty("code").GetString());
        Assert.Equal(2, (await _host.ChatAsync(chat)).GetProperty("messages").GetArrayLength());
        // The host leaves the dispatcher out, so a pass happens only when the test runs one.
        var dispatcher = ActivatorUtilities.CreateInstance<ChatWakeUpDispatcher>(_host.Factory.Services);
        Assert.Equal(0, await dispatcher.DeliverPendingAsync(Ct));

        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(HttpMethod.Put, $"/api/v1/chat/{chat}/agent", new { aiAgentId = other })).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Put, $"/api/v1/chat/{chat}/agent", new { aiAgentId = keeper })).Status);
        Assert.False((await _host.ChatAsync(chat)).GetProperty("agentMissing").GetBoolean());
        Assert.Equal(1, await dispatcher.DeliverPendingAsync(Ct));
        await _host.ChatIdleAsync(chat);
    }

    [Fact]
    public async Task A_chat_whose_type_cannot_resume_is_only_read_once_its_agent_is_deleted()
    {
        await StartAsync();
        var keeper = await CreateProviderAsync("Keeper", new { type = "copilot", isDefault = true });
        var gone = await CreateProviderAsync("Gone", new { type = "copilot" });
        var chat = await StartChatAsync(gone);
        Assert.Equal(HttpStatusCode.NoContent, (await DeleteAgentAsync(gone)).Status);

        var view = await _host.ChatAsync(chat);
        var (status, refusal) = await SayAsync(chat, "still there?");

        Assert.True(view.GetProperty("agentMissing").GetBoolean());
        Assert.False(view.GetProperty("agentReplaceable").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("This chat's agent has been deleted. Start a new chat.", refusal.GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(HttpMethod.Put, $"/api/v1/chat/{chat}/agent", new { aiAgentId = keeper })).Status);
    }

    [Fact]
    public async Task Deleting_an_agent_says_what_uses_it()
    {
        await StartAsync();
        await CreateProviderAsync("Keeper", new { isDefault = true });
        var used = await CreateProviderAsync("Used", new { tags = new[] { "Fast" } });
        var chat = await StartChatAsync(used);
        await SendAsync(HttpMethod.Put, $"/api/v1/chat/{chat}/name", new { name = "Release notes" });
        await _host.CreateAsync(new() { ["name"] = "Nightly", ["prompt"] = "Look.", ["cronExpression"] = "0 3 * * *", ["timeZone"] = "Etc/UTC", ["aiTag"] = "fast" });
        using (var scope = _host.Factory.Services.CreateScope())
        {
            var items = scope.ServiceProvider.GetRequiredService<IWorkItemManager>();
            var actor = ILD.Core.Services.Remote.WorkItemActor.Human("test");
            var open = await items.CreateWorkItemAsync(actor, "Open item", "d", null);
            await items.UpdateAsync(actor, open, "Open item", "d", aiProviderOverride: Core.Services.Remote.RemoteAiProviderOverrideMode.OverrideAll, aiProviderOverrideId: used);
        }

        var (status, body) = await SendAsync(HttpMethod.Get, $"/api/v1/aiagents/{used}/usage");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(
            [
                "Chats: 1, such as Release notes",
                "Schedules: 1, such as Nightly",
                "Work items overriding to it: Open item",
            ],
            Strings(body, "uses"));
        Assert.Equal(["What names its tags (Fast) runs on the default agent afterwards"], Strings(body, "notes"));
    }
}
