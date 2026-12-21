using ILD.Api.Controllers;
using ILD.Core.Services.Implementations.Network;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace ILD.Tests;

public sealed class NetworkControllerTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly Mock<IEgressPolicy> _policy = new();
    private readonly Mock<INetworkNotifier> _notifier = new();
    private readonly StubForwarderState _forwarder = new();
    private EgressPolicySnapshot _snapshot = EgressPolicySnapshot.Monitor;

    public NetworkControllerTests()
        => _policy.Setup(p => p.GetAsync(It.IsAny<CancellationToken>()))
            .Returns(() => ValueTask.FromResult(_snapshot));

    public void Dispose() => _db.Dispose();

    private static readonly NetworkEnforcementStatus Proxied = NetworkEnforcementStatus.FromEnvironment(EgressProxyOptions.Parse("3128"));

    private static IRunHostOperator Host(RunHostKind kind)
    {
        var host = new Mock<IRunHostOperator>();
        host.SetupGet(h => h.Kind).Returns(kind);
        host.Setup(h => h.DirectRoutesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        return host.Object;
    }

    private NetworkController Build(RunHostKind kind = RunHostKind.Container)
        => new(_db.Network, _db.NetworkForwards, _policy.Object, _notifier.Object, Proxied, _forwarder, Host(kind),
            _db.NetworkEdits(_policy.Object, _notifier.Object));

    private sealed class StubForwarderState : IEgressForwarderState
    {
        public Dictionary<Guid, string> Errors { get; } = new();

        public string? ListenErrorFor(Guid forwardId) => Errors.GetValueOrDefault(forwardId);
    }

    private static T Body<T>(IActionResult result)
    {
        var value = Assert.IsAssignableFrom<ObjectResult>(result).Value!;
        var json = System.Text.Json.JsonSerializer.Serialize(value);
        return System.Text.Json.JsonSerializer.Deserialize<T>(json, new System.Text.Json.JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
        })!;
    }

    private sealed record EntryView(Guid Id, string Host, NetworkListKind ListKind, Guid? AiProviderId);

    [Fact]
    public async Task Adding_an_entry_canonicalises_it()
    {
        var controller = Build();

        var result = await controller.AddEntry(new NetworkController.AddEntryRequest { Host = " *.GitHub.com ", ListKind = NetworkListKind.Whitelist }, TestContext.Current.CancellationToken);

        var created = Assert.IsType<CreatedAtActionResult>(result);
        var view = Body<EntryView>(created);
        Assert.Equal(".github.com", view.Host);
        Assert.Equal(NetworkListKind.Whitelist, view.ListKind);
        Assert.Null(view.AiProviderId);
        Assert.Equal(".github.com", Assert.Single(await _db.Network.GetEntriesAsync(TestContext.Current.CancellationToken)).Host);
    }

    private sealed record ProtectedView(string Id, string Name, string[] Hosts, string[] Addresses, string[] Ranges, bool Enabled);

    [Fact]
    public async Task The_protected_destinations_are_listed_and_a_toggle_is_stored_and_takes_effect_on_the_next_connection()
    {
        _snapshot = EgressPolicySnapshot.Monitor with
        {
            Protected = [new ProtectedDestination(ProtectedDestination.Database, "ILD database", ["db.example"], [System.Net.IPAddress.Parse("10.0.0.7")]),
                ProtectedDestination.LinkLocalRanges, ProtectedDestination.PrivateRanges],
        };
        var controller = Build();

        var listed = Body<ProtectedView[]>(await controller.GetProtected(TestContext.Current.CancellationToken));
        var set = Body<ProtectedView>(await controller.SetProtected(ProtectedDestination.Database, new NetworkController.SetProtectedRequest { Enabled = false }, TestContext.Current.CancellationToken));

        Assert.Equal(3, listed.Length);
        var view = listed[0];
        Assert.Equal(("database", "ILD database", true), (view.Id, view.Name, view.Enabled));
        Assert.Equal(["10.0.0.7"], view.Addresses);
        Assert.Empty(view.Ranges);
        Assert.Equal(["169.254.0.0/16", "fe80::/10", "fd00:ec2::254"], listed[1].Ranges);
        Assert.Equal(["10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "100.64.0.0/10", "fc00::/7"], listed[2].Ranges);
        Assert.False(set.Enabled);
        Assert.Equal("false", (await _db.Settings.GetByKeyAsync("network.protect.database", TestContext.Current.CancellationToken))!.Value);
        Assert.IsType<NotFoundResult>(await controller.SetProtected("nope", new NetworkController.SetProtectedRequest(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Adding_an_entry_that_exists_answers_with_the_existing_row_and_changes_nothing()
    {
        var controller = Build();
        var first = Body<EntryView>(Assert.IsType<CreatedAtActionResult>(
            await controller.AddEntry(new NetworkController.AddEntryRequest { Host = "api.example.com", ListKind = NetworkListKind.Blacklist }, TestContext.Current.CancellationToken)));

        var again = Body<EntryView>(Assert.IsType<OkObjectResult>(
            await controller.AddEntry(new NetworkController.AddEntryRequest { Host = "API.example.com." , ListKind = NetworkListKind.Blacklist }, TestContext.Current.CancellationToken)));

        Assert.Equal(first.Id, again.Id);
        Assert.Single(await _db.Network.GetEntriesAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task The_unique_index_refuses_a_duplicate_scoped_entry_inserted_behind_the_controllers_back()
    {
        var provider = new AiProvider { Id = Guid.NewGuid(), Name = "claude", Type = "claude-code", BaseUrl = "", Model = "" };
        await _db.Providers.CreateAiProviderAsync(provider);
        await _db.Network.AddEntryAsync(new NetworkPolicyEntry { Host = "api.example.com", ListKind = NetworkListKind.Whitelist, AiProviderId = provider.Id }, TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<DbUpdateException>(() => _db.Network.AddEntryAsync(
            new NetworkPolicyEntry { Host = "api.example.com", ListKind = NetworkListKind.Whitelist, AiProviderId = provider.Id }, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task An_undefined_list_kind_is_refused_before_anything_is_stored()
    {
        var controller = Build();

        var result = await controller.AddEntry(new NetworkController.AddEntryRequest { Host = "api.example.com", ListKind = (NetworkListKind)7 }, TestContext.Current.CancellationToken);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Empty(await _db.Network.GetEntriesAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_url_is_refused_with_the_reason_and_nothing_changes()
    {
        var controller = Build();

        var result = await controller.AddEntry(new NetworkController.AddEntryRequest { Host = "https://github.com", ListKind = NetworkListKind.Blacklist }, TestContext.Current.CancellationToken);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Empty(await _db.Network.GetEntriesAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_scope_to_an_unknown_provider_is_refused()
    {
        var controller = Build();

        var result = await controller.AddEntry(new NetworkController.AddEntryRequest { Host = "api.example.com", ListKind = NetworkListKind.Whitelist, AiProviderId = Guid.NewGuid() }, TestContext.Current.CancellationToken);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task Deleting_an_entry()
    {
        var entry = new NetworkPolicyEntry { Host = "api.example.com", ListKind = NetworkListKind.Blacklist };
        await _db.Network.AddEntryAsync(entry, TestContext.Current.CancellationToken);
        var controller = Build();

        Assert.IsType<NoContentResult>(await controller.DeleteEntry(entry.Id, TestContext.Current.CancellationToken));
        Assert.IsType<NotFoundResult>(await controller.DeleteEntry(entry.Id, TestContext.Current.CancellationToken));

        Assert.Empty(await _db.Network.GetEntriesAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task An_installers_entry_is_its_own_scope_beside_the_global_one_and_is_never_a_provider_entry_too()
    {
        var ct = TestContext.Current.CancellationToken;
        var controller = Build();

        var installers = Assert.IsType<CreatedAtActionResult>(await controller.AddEntry(
            new NetworkController.AddEntryRequest { Host = "registry.example", ListKind = NetworkListKind.Whitelist, Installers = true }, ct));
        var global = Assert.IsType<CreatedAtActionResult>(await controller.AddEntry(
            new NetworkController.AddEntryRequest { Host = "registry.example", ListKind = NetworkListKind.Whitelist }, ct));
        var again = await controller.AddEntry(new NetworkController.AddEntryRequest { Host = "registry.example", ListKind = NetworkListKind.Whitelist, Installers = true }, ct);
        var both = await controller.AddEntry(new NetworkController.AddEntryRequest
        {
            Host = "other.example", ListKind = NetworkListKind.Whitelist, Installers = true, AiProviderId = await SeedProviderAsync(),
        }, ct);

        Assert.NotEqual(Body<EntryView>(installers).Id, Body<EntryView>(global).Id);
        Assert.IsType<OkObjectResult>(again);
        Assert.IsType<BadRequestObjectResult>(both);
        Assert.Equal(1, (await _db.Network.GetEntriesAsync(ct)).Count(e => e.Installers));
        Assert.Equal(1, (await _db.Network.GetEntriesAsync(ct)).Count(e => !e.Installers));
    }

    [Fact]
    public async Task A_log_entry_an_installer_made_is_promoted_to_the_installers_scope_on_request()
    {
        var ct = TestContext.Current.CancellationToken;
        var logged = new NetworkLogEntry { Host = "binaries.example", Port = 443, Timestamp = DateTime.UtcNow, Decision = NetworkDecision.Blocked, Installer = "repo-1" };
        await _db.Network.AppendLogAsync(new[] { logged }, ct);
        var controller = Build();

        Assert.IsType<CreatedAtActionResult>(await controller.WhitelistFromLog(logged.Id, new NetworkController.AddFromLogRequest { ScopeToInstallers = true }, ct));

        var entry = Assert.Single(await _db.Network.GetEntriesAsync(ct));
        Assert.True(entry.Installers);
        Assert.Null(entry.AiProviderId);
    }

    [Fact]
    public async Task A_log_entry_can_be_promoted_to_either_list_globally_or_scoped_to_its_provider()
    {
        var provider = new AiProvider { Id = Guid.NewGuid(), Name = "claude", Type = "claude-code", BaseUrl = "", Model = "" };
        await _db.Providers.CreateAiProviderAsync(provider);
        var logged = new NetworkLogEntry { Host = "registry.npmjs.org", Port = 443, Timestamp = DateTime.UtcNow, Decision = NetworkDecision.Blocked, AiProviderId = provider.Id };
        await _db.Network.AppendLogAsync(new[] { logged }, TestContext.Current.CancellationToken);
        var controller = Build();

        var global = Body<EntryView>(Assert.IsType<CreatedAtActionResult>(await controller.WhitelistFromLog(logged.Id, null, TestContext.Current.CancellationToken)));
        var scoped = Body<EntryView>(Assert.IsType<CreatedAtActionResult>(
            await controller.BlacklistFromLog(logged.Id, new NetworkController.AddFromLogRequest { ScopeToProvider = true }, TestContext.Current.CancellationToken)));

        Assert.Equal(("registry.npmjs.org", NetworkListKind.Whitelist, (Guid?)null), (global.Host, global.ListKind, global.AiProviderId));
        Assert.Equal(("registry.npmjs.org", NetworkListKind.Blacklist, (Guid?)provider.Id), (scoped.Host, scoped.ListKind, scoped.AiProviderId));

        // Promoting the same line twice does not duplicate the entry.
        Assert.IsType<OkObjectResult>(await controller.WhitelistFromLog(logged.Id, null, TestContext.Current.CancellationToken));
        Assert.Equal(2, (await _db.Network.GetEntriesAsync(TestContext.Current.CancellationToken)).Count);

        Assert.IsType<NotFoundResult>(await controller.WhitelistFromLog(Guid.NewGuid(), null, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(".example.com")]
    [InlineData("*.com")]
    public async Task A_log_row_whose_host_was_sent_as_a_pattern_cannot_become_a_rule(string host)
    {
        var ct = TestContext.Current.CancellationToken;
        var logged = new NetworkLogEntry { Host = host, Port = 443, Timestamp = DateTime.UtcNow, Decision = NetworkDecision.Blocked };
        await _db.Network.AppendLogAsync(new[] { logged }, ct);

        Assert.IsType<BadRequestObjectResult>(await Build().WhitelistFromLog(logged.Id, null, ct));

        Assert.Empty(await _db.Network.GetEntriesAsync(ct));
    }

    [Fact]
    public async Task Clearing_the_log_empties_it_and_broadcasts()
    {
        await _db.Network.AppendLogAsync(new[]
        {
            new NetworkLogEntry { Host = "a.example", Port = 443, Timestamp = DateTime.UtcNow, Decision = NetworkDecision.Advisory },
            new NetworkLogEntry { Host = "b.example", Port = 80, Timestamp = DateTime.UtcNow, Decision = NetworkDecision.Advisory },
        }, TestContext.Current.CancellationToken);
        var controller = Build();

        Assert.Equal(2, Body<Dictionary<string, int>>(await controller.ClearLog(TestContext.Current.CancellationToken))["removed"]);

        Assert.Empty((await _db.Network.GetLogPageAsync(new NetworkLogQuery(10), TestContext.Current.CancellationToken)).Entries);
        _notifier.Verify(n => n.LogClearedAsync(), Times.Once);
    }

    [Fact]
    public async Task The_log_is_read_newest_first_and_capped()
    {
        var now = DateTime.UtcNow;
        await _db.Network.AppendLogAsync(Enumerable.Range(0, 5).Select(i => new NetworkLogEntry
        {
            Host = $"h{i}.example", Port = 443, Timestamp = now.AddSeconds(i), Decision = NetworkDecision.Allowed,
        }).ToList(), TestContext.Current.CancellationToken);
        var controller = Build();

        var page = Body<LogPageView>(await controller.GetLog(take: 2, ct: TestContext.Current.CancellationToken)).Entries;

        Assert.Equal(new[] { "h4.example", "h3.example" }, page.Select(e => e.Host));
    }

    private sealed record LogPageView(List<LogRowView> Entries, bool HasMore);
    private sealed record LogRowView(Guid Id, string Host, DateTime Timestamp, Guid? RunId, Guid? ChatSessionId, string? WorkItemId);

    private LoopRun AddRun(string workItemId)
    {
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "t" };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1 };
        var run = new LoopRun { Id = Guid.NewGuid(), WorkItemId = workItemId, LoopTemplateVersionId = version.Id, Status = LoopRunStatus.Completed };
        _db.Context.AddRange(template, version, run);
        _db.Context.SaveChanges();
        return run;
    }

    private Task AppendRows(int count, DateTime start, TimeSpan step, Guid? runId = null, Guid? chatId = null, string prefix = "h")
        => _db.Network.AppendLogAsync(Enumerable.Range(0, count).Select(i => new NetworkLogEntry
        {
            Id = Guid.NewGuid(), Host = $"{prefix}{i}.example", Port = 443, Timestamp = start + step * i,
            Decision = NetworkDecision.Allowed, RunId = runId, ChatSessionId = chatId,
        }).ToList(), TestContext.Current.CancellationToken);

    private async Task<List<LogRowView>> ReadAll(int take, Guid? runId = null, Guid? chatId = null, string? workItemId = null)
    {
        var rows = new List<LogRowView>();
        LogPageView page;
        do
        {
            var last = rows.Count > 0 ? rows[^1] : null;
            page = Body<LogPageView>(await Build().GetLog(take, last?.Timestamp, last?.Id, runId, chatId, workItemId, TestContext.Current.CancellationToken));
            rows.AddRange(page.Entries);
        }
        while (page.HasMore);
        return rows;
    }

    [Fact]
    public async Task Paging_back_through_the_log_reaches_every_row_once_even_when_timestamps_are_equal()
    {
        var start = DateTime.UtcNow.AddHours(-5);
        await AppendRows(450, start, TimeSpan.FromSeconds(1));
        await AppendRows(60, start.AddMinutes(3), TimeSpan.Zero, prefix: "same");

        var rows = await ReadAll(200);

        Assert.Equal(510, rows.Count);
        Assert.Equal(510, rows.Select(r => r.Id).Distinct().Count());
        Assert.Equal(rows.OrderByDescending(r => r.Timestamp).ThenByDescending(r => r.Id).Select(r => r.Id), rows.Select(r => r.Id));
    }

    [Fact]
    public async Task The_first_page_says_whether_older_rows_remain()
    {
        await AppendRows(3, DateTime.UtcNow.AddHours(-1), TimeSpan.FromSeconds(1));

        Assert.True(Body<LogPageView>(await Build().GetLog(take: 2, ct: TestContext.Current.CancellationToken)).HasMore);
        Assert.False(Body<LogPageView>(await Build().GetLog(take: 3, ct: TestContext.Current.CancellationToken)).HasMore);
    }

    [Fact]
    public async Task The_log_filters_by_run_chat_and_work_item_together_with_paging()
    {
        var start = DateTime.UtcNow.AddHours(-5);
        var runA = AddRun("WI-1");
        var runB = AddRun("WI-1");
        var runC = AddRun("WI-2");
        var chat = Guid.NewGuid();
        await AppendRows(120, start, TimeSpan.FromSeconds(1), runId: runA.Id, prefix: "a");
        await AppendRows(120, start.AddSeconds(1), TimeSpan.FromSeconds(1), runId: runB.Id, prefix: "b");
        await AppendRows(120, start.AddSeconds(2), TimeSpan.FromSeconds(1), runId: runC.Id, prefix: "c");
        await AppendRows(120, start.AddSeconds(3), TimeSpan.FromSeconds(1), chatId: chat, prefix: "d");
        await AppendRows(120, start.AddSeconds(4), TimeSpan.FromSeconds(1), prefix: "old");

        var byRun = await ReadAll(50, runId: runA.Id);
        var byChat = await ReadAll(50, chatId: chat);
        var byItem = await ReadAll(50, workItemId: "WI-1");
        var combined = await ReadAll(50, runId: runC.Id, workItemId: "WI-1");

        Assert.Equal(120, byRun.Count);
        Assert.All(byRun, r => Assert.Equal(runA.Id, r.RunId));
        Assert.Equal(120, byChat.Count);
        Assert.All(byChat, r => Assert.Equal(chat, r.ChatSessionId));
        Assert.Equal(240, byItem.Count);
        Assert.All(byItem, r => Assert.Contains(r.RunId, new Guid?[] { runA.Id, runB.Id }));
        Assert.Equal(byItem.Select(r => r.Id).Distinct().Count(), byItem.Count);
        Assert.All(byItem, r => Assert.Equal("WI-1", r.WorkItemId));
        Assert.All(byRun, r => Assert.Equal("WI-1", r.WorkItemId));
        Assert.All(byChat, r => Assert.Null(r.WorkItemId));
        Assert.Empty(combined);
    }

    [Fact]
    public async Task The_work_item_filter_ignores_case()
    {
        var run = AddRun("WI-838");
        await AppendRows(3, DateTime.UtcNow.AddHours(-1), TimeSpan.FromSeconds(1), runId: run.Id);

        Assert.Equal(3, (await ReadAll(50, workItemId: "wi-838")).Count);
        Assert.Equal(3, (await ReadAll(50, workItemId: "WI-838")).Count);
    }

    private sealed record ForwardView(
        Guid Id, string Name, string Host, int Port, int LocalPort, NetworkDecision Decision, string? ListenError);

    private static NetworkController.AddForwardRequest Forward(
        string name = "postgres", string host = "postgres", int port = 5432, int localPort = 15432)
        => new() { Name = name, Host = host, Port = port, LocalPort = localPort };

    [Fact]
    public async Task Adding_a_forward_canonicalises_its_host()
    {
        var controller = Build();

        var created = Assert.IsType<CreatedAtActionResult>(
            await controller.AddForward(Forward(name: " postgres ", host: " POSTGRES. "), TestContext.Current.CancellationToken));

        var view = Body<ForwardView>(created);
        Assert.Equal(("postgres", "postgres", 5432, 15432), (view.Name, view.Host, view.Port, view.LocalPort));
        Assert.Equal(NetworkDecision.Advisory, view.Decision);
        Assert.Null(view.ListenError);
    }

    [Theory]
    [InlineData(".example.com")]
    [InlineData("*.example.com")]
    public async Task A_pattern_is_not_a_destination_and_is_refused(string host)
    {
        var controller = Build();

        var result = await controller.AddForward(Forward(host: host), TestContext.Current.CancellationToken);

        Assert.Contains("not a pattern", Body<Dictionary<string, string>>(result)["error"]);
        Assert.Empty(await _db.NetworkForwards.GetForwardsAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("", "postgres", 5432, 15432)]
    [InlineData("postgres", "https://postgres", 5432, 15432)]
    [InlineData("postgres", "postgres:5432", 5432, 15432)]
    [InlineData("postgres", "postgres", 0, 15432)]
    [InlineData("postgres", "postgres", 70000, 15432)]
    [InlineData("postgres", "postgres", 5432, 0)]
    [InlineData("postgres", "postgres", 5432, 65536)]
    public async Task An_unusable_forward_is_refused_before_anything_is_stored(string name, string host, int port, int localPort)
    {
        var controller = Build();

        Assert.IsType<BadRequestObjectResult>(await controller.AddForward(Forward(name, host, port, localPort), TestContext.Current.CancellationToken));

        Assert.Empty(await _db.NetworkForwards.GetForwardsAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_local_port_already_forwarded_is_refused_with_what_holds_it()
    {
        var controller = Build();
        await controller.AddForward(Forward(), TestContext.Current.CancellationToken);

        var result = await controller.AddForward(Forward(name: "redis", host: "cache", port: 6379), TestContext.Current.CancellationToken);

        Assert.Contains("postgres:5432", Body<Dictionary<string, string>>(result)["error"]);
        Assert.Single(await _db.NetworkForwards.GetForwardsAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task The_unique_index_refuses_a_second_forward_on_a_local_port_behind_the_controllers_back()
    {
        await _db.NetworkForwards.AddForwardAsync(new NetworkForwardEntry { Name = "a", Host = "a.example", Port = 1, LocalPort = 15432 }, TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<DbUpdateException>(() => _db.NetworkForwards.AddForwardAsync(
            new NetworkForwardEntry { Name = "b", Host = "b.example", Port = 2, LocalPort = 15432 }, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_forward_reads_back_with_the_current_verdict_on_its_host_and_its_listener_state()
    {
        var controller = Build();
        var created = Body<ForwardView>(Assert.IsType<CreatedAtActionResult>(await controller.AddForward(Forward(), TestContext.Current.CancellationToken)));
        _forwarder.Errors[created.Id] = "Local port 15432 is already in use by something else";
        _snapshot = new EgressPolicySnapshot(NetworkMode.Whitelist, Array.Empty<NetworkPolicyEntry>());

        var blocked = Assert.Single(Body<List<ForwardView>>(await controller.GetForwards(TestContext.Current.CancellationToken)));
        Assert.Equal(NetworkDecision.Blocked, blocked.Decision);
        Assert.Contains("already in use", blocked.ListenError);

        _snapshot = new EgressPolicySnapshot(NetworkMode.Whitelist, new[]
        {
            new NetworkPolicyEntry { Host = "postgres", ListKind = NetworkListKind.Whitelist },
        });

        Assert.Equal(NetworkDecision.Allowed, Assert.Single(Body<List<ForwardView>>(await controller.GetForwards(TestContext.Current.CancellationToken))).Decision);
    }

    private async Task<ForwardView> SeedForwardAsync(NetworkController controller, string name = "postgres", string host = "postgres", int port = 5432, int localPort = 15432)
    {
        var created = Body<ForwardView>(Assert.IsType<CreatedAtActionResult>(
            await controller.AddForward(Forward(name, host, port, localPort), TestContext.Current.CancellationToken)));
        return created;
    }

    private async Task<NetworkForwardEntry> StoredAsync(Guid id)
        => Assert.Single(await _db.NetworkForwards.GetForwardsAsync(TestContext.Current.CancellationToken), f => f.Id == id);

    [Fact]
    public async Task Updating_a_forward_changes_all_four_fields_keeps_its_identity()
    {
        var controller = Build();
        var seeded = await SeedForwardAsync(controller);
        var before = await StoredAsync(seeded.Id);

        var result = await controller.UpdateForward(
            seeded.Id, Forward(name: " cache ", host: " REDIS.Example. ", port: 6379, localPort: 16379), TestContext.Current.CancellationToken);

        Assert.IsType<OkObjectResult>(result);
        var view = Body<ForwardView>(result);
        Assert.Equal((seeded.Id, "cache", "redis.example", 6379, 16379), (view.Id, view.Name, view.Host, view.Port, view.LocalPort));
        Assert.Equal(NetworkDecision.Advisory, view.Decision);
        var stored = await StoredAsync(seeded.Id);
        Assert.Equal(("cache", "redis.example", 6379, 16379), (stored.Name, stored.Host, stored.Port, stored.LocalPort));
        Assert.Equal(before.CreatedAt, stored.CreatedAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_forward_keeps_its_own_local_port_when_saved_unchanged_or_with_only_its_name_changed(bool renameOnly)
    {
        var controller = Build();
        var seeded = await SeedForwardAsync(controller);

        var result = await controller.UpdateForward(
            seeded.Id, Forward(name: renameOnly ? "primary" : "postgres"), TestContext.Current.CancellationToken);

        var view = Body<ForwardView>(Assert.IsType<OkObjectResult>(result));
        Assert.Equal(15432, view.LocalPort);
        Assert.Equal(renameOnly ? "primary" : "postgres", (await StoredAsync(seeded.Id)).Name);
        Assert.Equal(15432, (await StoredAsync(seeded.Id)).LocalPort);
    }

    [Fact]
    public async Task Moving_a_forward_onto_another_forwards_local_port_is_refused_and_both_stay_as_they_were()
    {
        var controller = Build();
        var mine = await SeedForwardAsync(controller, name: "redis", host: "cache", port: 6379, localPort: 16379);
        var other = await SeedForwardAsync(controller);

        var result = await controller.UpdateForward(mine.Id, Forward(name: "renamed", host: "other", port: 1, localPort: 15432), TestContext.Current.CancellationToken);

        var bad = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal("Local port 15432 already forwards to postgres:5432", Body<Dictionary<string, string>>(bad)["error"]);
        var storedMine = await StoredAsync(mine.Id);
        Assert.Equal(("redis", "cache", 6379, 16379), (storedMine.Name, storedMine.Host, storedMine.Port, storedMine.LocalPort));
        var storedOther = await StoredAsync(other.Id);
        Assert.Equal(("postgres", "postgres", 5432, 15432), (storedOther.Name, storedOther.Host, storedOther.Port, storedOther.LocalPort));
    }

    [Fact]
    public async Task Updating_an_unknown_forward_is_not_found_and_creates_nothing()
    {
        var controller = Build();

        var result = await controller.UpdateForward(Guid.NewGuid(), Forward(), TestContext.Current.CancellationToken);

        Assert.IsType<NotFoundResult>(result);
        Assert.Empty(await _db.NetworkForwards.GetForwardsAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("", "postgres", 5432, 15432)]
    [InlineData("   ", "postgres", 5432, 15432)]
    [InlineData("postgres", "https://postgres", 5432, 15432)]
    [InlineData("postgres", "postgres:5432", 5432, 15432)]
    [InlineData("postgres", ".example.com", 5432, 15432)]
    [InlineData("postgres", "*.example.com", 5432, 15432)]
    [InlineData("postgres", "postgres", 0, 15432)]
    [InlineData("postgres", "postgres", 70000, 15432)]
    [InlineData("postgres", "postgres", 5432, 0)]
    [InlineData("postgres", "postgres", 5432, 65536)]
    public async Task An_unusable_update_is_refused_and_the_forward_stays_as_it_was(string name, string host, int port, int localPort)
    {
        var controller = Build();
        var seeded = await SeedForwardAsync(controller);

        var result = await controller.UpdateForward(seeded.Id, Forward(name, host, port, localPort), TestContext.Current.CancellationToken);

        Assert.False(string.IsNullOrWhiteSpace(Body<Dictionary<string, string>>(Assert.IsType<BadRequestObjectResult>(result))["error"]));
        var stored = await StoredAsync(seeded.Id);
        Assert.Equal(("postgres", "postgres", 5432, 15432), (stored.Name, stored.Host, stored.Port, stored.LocalPort));
    }

    [Fact]
    public async Task A_name_over_the_limit_after_trimming_is_refused_on_update_but_a_padded_one_at_the_limit_is_kept()
    {
        var controller = Build();
        var seeded = await SeedForwardAsync(controller);

        Assert.IsType<BadRequestObjectResult>(await controller.UpdateForward(seeded.Id, Forward(name: new string('n', 129)), TestContext.Current.CancellationToken));
        Assert.Equal("postgres", (await StoredAsync(seeded.Id)).Name);

        Assert.IsType<OkObjectResult>(await controller.UpdateForward(seeded.Id, Forward(name: " " + new string('n', 128) + " "), TestContext.Current.CancellationToken));
        Assert.Equal(new string('n', 128), (await StoredAsync(seeded.Id)).Name);
    }

    [Fact]
    public async Task The_unique_index_refuses_moving_a_forward_onto_another_local_port_behind_the_controllers_back()
    {
        var ct = TestContext.Current.CancellationToken;
        await _db.NetworkForwards.AddForwardAsync(new NetworkForwardEntry { Name = "a", Host = "a.example", Port = 1, LocalPort = 15432 }, ct);
        var b = new NetworkForwardEntry { Name = "b", Host = "b.example", Port = 2, LocalPort = 15433 };
        await _db.NetworkForwards.AddForwardAsync(b, ct);

        await Assert.ThrowsAsync<DbUpdateException>(() => _db.NetworkForwards.UpdateForwardAsync(b.Id, "b", "b.example", 2, 15432, ct));
    }

    [Fact]
    public async Task Deleting_a_forward()
    {
        var controller = Build();
        var created = Body<ForwardView>(Assert.IsType<CreatedAtActionResult>(await controller.AddForward(Forward(), TestContext.Current.CancellationToken)));

        Assert.IsType<NoContentResult>(await controller.DeleteForward(created.Id, TestContext.Current.CancellationToken));
        Assert.IsType<NotFoundResult>(await controller.DeleteForward(created.Id, TestContext.Current.CancellationToken));

        Assert.Empty(await _db.NetworkForwards.GetForwardsAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(RunHostKind.Local, "advisory")]
    [InlineData(RunHostKind.Container, "unverified")]
    [InlineData(RunHostKind.Kubernetes, "unverified")]
    public async Task Status_reports_enforcement_by_where_runs_execute(RunHostKind kind, string enforcement)
    {
        var status = Body<Dictionary<string, object>>(await Build(kind).GetStatus(TestContext.Current.CancellationToken));

        Assert.Equal(enforcement, status["enforcement"].ToString());
        Assert.Equal(Proxied.ReasonFor(kind), status["reason"].ToString());
        Assert.Equal(kind != RunHostKind.Local, bool.Parse(status["contained"].ToString()!));
        Assert.Equal("True", status["proxyEnabled"].ToString());
        Assert.Equal("3128", status["proxyPort"].ToString());
        Assert.False(status.ContainsKey("offAvailable"));
        Assert.Equal("[]", status["directRoutes"].ToString());
    }

    private sealed record UpdatedEntryView(Guid Id, string Host, NetworkListKind ListKind, Guid? AiProviderId, DateTime CreatedAt);

    private static NetworkController.AddEntryRequest Rule(string host = "api.example.com", NetworkListKind kind = NetworkListKind.Whitelist, Guid? provider = null)
        => new() { Host = host, ListKind = kind, AiProviderId = provider };

    private async Task<NetworkPolicyEntry> SeedRuleAsync(string host = "api.example.com", NetworkListKind kind = NetworkListKind.Whitelist, Guid? provider = null)
    {
        await _db.Network.AddEntryAsync(new NetworkPolicyEntry { Host = host, ListKind = kind, AiProviderId = provider }, TestContext.Current.CancellationToken);
        return (await _db.Network.FindEntryAsync(kind, host, provider, TestContext.Current.CancellationToken))!;
    }

    private async Task<Guid> SeedProviderAsync(string name = "claude")
    {
        var provider = new AiProvider { Id = Guid.NewGuid(), Name = name, Type = "claude-code", BaseUrl = "", Model = "" };
        await _db.Providers.CreateAiProviderAsync(provider);
        return provider.Id;
    }

    private async Task<NetworkPolicyEntry> StoredRuleAsync(Guid id)
        => (await _db.Network.GetEntryAsync(id, TestContext.Current.CancellationToken))!;

    private sealed record DestinationView(string Host, int Count, DateTime LastSeen, bool Allowed);

    private async Task LogAsync(string host, Guid? provider = null, string? installer = null, DateTime? at = null, string? reason = null)
        => await _db.Network.AppendLogAsync([new NetworkLogEntry { Id = Guid.NewGuid(), Host = host, Port = 443, Timestamp = at ?? DateTime.UtcNow, Decision = NetworkDecision.Advisory, AiProviderId = provider, Installer = installer, Reason = reason }], TestContext.Current.CancellationToken);

    [Fact]
    public async Task The_log_destinations_of_a_scope_are_counted_marked_when_allowed_and_leave_out_what_the_lists_do_not_decide()
    {
        var mine = await SeedProviderAsync("mine");
        var other = await SeedProviderAsync("other");
        await LogAsync("registry.example", mine);
        await LogAsync("registry.example", mine);
        await LogAsync("api.example", mine);
        await LogAsync("elsewhere.example", other);
        await LogAsync("old.example", mine, at: DateTime.UtcNow.AddDays(-30));
        await LogAsync("loopback.example", mine, reason: "loopback");
        await LogAsync("pypi.example", installer: "agents");
        await SeedRuleAsync("api.example", provider: mine);

        var forProvider = Body<List<DestinationView>>(await Build().GetLogDestinations("provider", mine, 7, TestContext.Current.CancellationToken));
        var forInstallers = Body<List<DestinationView>>(await Build().GetLogDestinations("installers", null, 7, TestContext.Current.CancellationToken));
        var forGlobal = Body<List<DestinationView>>(await Build().GetLogDestinations("global", null, 7, TestContext.Current.CancellationToken));

        Assert.Equal([("registry.example", 2, false), ("api.example", 1, true)], forProvider.Select(d => (d.Host, d.Count, d.Allowed)));
        Assert.Equal(["pypi.example"], forInstallers.Select(d => d.Host));
        Assert.Equal(["registry.example", "api.example", "elsewhere.example"], forGlobal.Select(d => d.Host));
        Assert.Equal([("registry.example", false), ("api.example", true), ("elsewhere.example", false)], forGlobal.Select(d => (d.Host, d.Allowed)));
    }

    [Fact]
    public async Task A_host_is_allowed_for_all_providers_only_when_every_provider_that_used_it_is_allowed_it()
    {
        var first = await SeedProviderAsync("first");
        var second = await SeedProviderAsync("second");
        await LogAsync("shared.example", first);
        await LogAsync("shared.example", second);
        await LogAsync("both.example", first);
        await LogAsync("both.example", second);
        await SeedRuleAsync("shared.example", provider: first);
        await SeedRuleAsync("both.example", provider: first);
        await SeedRuleAsync("both.example", provider: second);

        var forGlobal = Body<List<DestinationView>>(await Build().GetLogDestinations("global", null, 7, TestContext.Current.CancellationToken));

        Assert.Equal([("both.example", 2, true), ("shared.example", 2, false)], forGlobal.Select(d => (d.Host, d.Count, d.Allowed)));
    }

    [Fact]
    public async Task A_log_destinations_request_needs_a_scope_that_makes_sense()
    {
        var ct = TestContext.Current.CancellationToken;

        Assert.IsType<BadRequestObjectResult>(await Build().GetLogDestinations("provider", null, 7, ct));
        Assert.IsType<BadRequestObjectResult>(await Build().GetLogDestinations("global", Guid.NewGuid(), 7, ct));
        Assert.IsType<BadRequestObjectResult>(await Build().GetLogDestinations("nowhere", null, 7, ct));
    }

    [Fact]
    public async Task Allowing_hosts_from_the_log_writes_only_the_chosen_ones_in_the_chosen_scope()
    {
        var provider = await SeedProviderAsync();
        await SeedRuleAsync("keep.example", provider: provider);

        var result = await Build().AddAllowed(Request("provider", provider, "api.example", ".Cdn.Example", "api.example", "keep.example"), TestContext.Current.CancellationToken);

        Assert.IsType<OkObjectResult>(result);
        var stored = await _db.Network.GetEntriesAsync(TestContext.Current.CancellationToken);
        Assert.Equal(
            [("api.example", provider, false), (".cdn.example", provider, false), ("keep.example", provider, false)],
            stored.OrderBy(e => e.CreatedAt).Select(e => (e.Host, e.AiProviderId, e.Installers)).OrderBy(e => e.Host == "keep.example" ? 2 : 0).ToArray());
        Assert.All(stored, e => Assert.Equal(NetworkListKind.Whitelist, e.ListKind));
    }

    [Fact]
    public async Task Allowing_hosts_for_the_installers_writes_installers_entries_and_one_bad_pattern_writes_nothing()
    {
        var ct = TestContext.Current.CancellationToken;

        Assert.IsType<OkObjectResult>(await Build().AddAllowed(Request("installers", null, "pypi.example"), ct));
        Assert.IsType<BadRequestObjectResult>(await Build().AddAllowed(Request("global", null, "fine.example", "not a host"), ct));
        Assert.IsType<BadRequestObjectResult>(await Build().AddAllowed(Request("provider", null, "fine.example"), ct));

        var entry = Assert.Single(await _db.Network.GetEntriesAsync(ct));
        Assert.Equal(("pypi.example", true), (entry.Host, entry.Installers));
    }

    private static NetworkController.AddAllowedRequest Request(string scope, Guid? provider, params string[] patterns)
        => new() { Scope = scope, AiProviderId = provider, Entries = [.. patterns] };

    [Fact]
    public async Task Updating_a_rules_host_canonicalises_it_and_keeps_its_identity()
    {
        var seeded = await SeedRuleAsync("typo.example.com");
        var before = await StoredRuleAsync(seeded.Id);

        var result = await Build().UpdateEntry(seeded.Id, Rule(" *.Example.COM "), TestContext.Current.CancellationToken);

        Assert.IsType<OkObjectResult>(result);
        var view = Body<UpdatedEntryView>(result);
        Assert.Equal((seeded.Id, ".example.com", NetworkListKind.Whitelist, (Guid?)null), (view.Id, view.Host, view.ListKind, view.AiProviderId));
        Assert.Equal(before.CreatedAt, view.CreatedAt);
        var stored = await StoredRuleAsync(seeded.Id);
        Assert.Equal((".example.com", NetworkListKind.Whitelist, (Guid?)null, before.CreatedAt), (stored.Host, stored.ListKind, stored.AiProviderId, stored.CreatedAt));
        Assert.Single(await _db.Network.GetEntriesAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Updating_a_rules_kind_changes_only_the_kind()
    {
        var seeded = await SeedRuleAsync();

        var result = await Build().UpdateEntry(seeded.Id, Rule(kind: NetworkListKind.Blacklist), TestContext.Current.CancellationToken);

        Assert.Equal(NetworkListKind.Blacklist, Body<UpdatedEntryView>(result).ListKind);
        var stored = await StoredRuleAsync(seeded.Id);
        Assert.Equal(("api.example.com", NetworkListKind.Blacklist, (Guid?)null), (stored.Host, stored.ListKind, stored.AiProviderId));
        Assert.Single(await _db.Network.GetEntriesAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Updating_a_rules_scope_moves_it_to_a_provider_and_back_to_all_providers()
    {
        var provider = await SeedProviderAsync();
        var seeded = await SeedRuleAsync();
        var controller = Build();

        var scoped = await controller.UpdateEntry(seeded.Id, Rule(provider: provider), TestContext.Current.CancellationToken);

        Assert.Equal(provider, Body<UpdatedEntryView>(scoped).AiProviderId);
        Assert.Equal(provider, (await StoredRuleAsync(seeded.Id)).AiProviderId);

        var global = await controller.UpdateEntry(seeded.Id, Rule(provider: null), TestContext.Current.CancellationToken);

        Assert.Null(Body<UpdatedEntryView>(global).AiProviderId);
        var stored = await StoredRuleAsync(seeded.Id);
        Assert.Null(stored.AiProviderId);
        Assert.Equal("api.example.com", stored.Host);
        Assert.Single(await _db.Network.GetEntriesAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(".example.com")]
    [InlineData("*.example.com")]
    public async Task A_rule_saved_unchanged_or_in_an_equivalent_spelling_stays_as_it_was(string spelling)
    {
        var seeded = await SeedRuleAsync(".example.com", NetworkListKind.Blacklist);
        var before = await StoredRuleAsync(seeded.Id);

        var result = await Build().UpdateEntry(seeded.Id, Rule(spelling, NetworkListKind.Blacklist), TestContext.Current.CancellationToken);

        Assert.IsType<OkObjectResult>(result);
        var view = Body<UpdatedEntryView>(result);
        Assert.Equal((seeded.Id, ".example.com", NetworkListKind.Blacklist), (view.Id, view.Host, view.ListKind));
        var stored = await StoredRuleAsync(seeded.Id);
        Assert.Equal((".example.com", NetworkListKind.Blacklist, (Guid?)null, before.CreatedAt), (stored.Host, stored.ListKind, stored.AiProviderId, stored.CreatedAt));
        Assert.Single(await _db.Network.GetEntriesAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Turning_a_rule_into_a_copy_of_another_is_refused_and_both_stay_as_they_were()
    {
        var provider = await SeedProviderAsync();
        var mine = await SeedRuleAsync("mine.example.com", NetworkListKind.Whitelist, provider);
        var other = await SeedRuleAsync(".other.example.com", NetworkListKind.Whitelist, provider);

        var result = await Build().UpdateEntry(mine.Id, Rule("*.Other.example.com", NetworkListKind.Whitelist, provider), TestContext.Current.CancellationToken);

        var bad = Assert.IsType<BadRequestObjectResult>(result);
        var message = Body<Dictionary<string, string>>(bad)["error"];
        Assert.Contains("already exists", message);
        Assert.Contains(".other.example.com", message);
        var rules = await _db.Network.GetEntriesAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, rules.Count);
        Assert.Equal("mine.example.com", (await StoredRuleAsync(mine.Id)).Host);
        Assert.Equal(".other.example.com", (await StoredRuleAsync(other.Id)).Host);
    }

    [Fact]
    public async Task The_same_host_on_another_scope_or_kind_is_not_a_duplicate()
    {
        var provider = await SeedProviderAsync();
        await SeedRuleAsync("api.example.com", NetworkListKind.Whitelist, provider);
        await SeedRuleAsync("api.example.com", NetworkListKind.Blacklist);
        var mine = await SeedRuleAsync("mine.example.com");

        var result = await Build().UpdateEntry(mine.Id, Rule("api.example.com"), TestContext.Current.CancellationToken);

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal(3, (await _db.Network.GetEntriesAsync(TestContext.Current.CancellationToken)).Count);
    }

    [Fact]
    public async Task Updating_an_unknown_rule_is_not_found_and_creates_nothing()
    {
        var result = await Build().UpdateEntry(Guid.NewGuid(), Rule(), TestContext.Current.CancellationToken);

        Assert.IsType<NotFoundResult>(result);
        Assert.Empty(await _db.Network.GetEntriesAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task An_unusable_rule_update_is_refused_and_the_rule_stays_as_it_was()
    {
        var seeded = await SeedRuleAsync();
        var controller = Build();
        var ct = TestContext.Current.CancellationToken;

        var results = new[]
        {
            await controller.UpdateEntry(seeded.Id, Rule(kind: (NetworkListKind)7), ct),
            await controller.UpdateEntry(seeded.Id, Rule("https://github.com"), ct),
            await controller.UpdateEntry(seeded.Id, Rule(provider: Guid.NewGuid()), ct),
        };

        foreach (var result in results)
        {
            var bad = Assert.IsType<BadRequestObjectResult>(result);
            Assert.False(string.IsNullOrWhiteSpace(Body<Dictionary<string, string>>(bad)["error"]));
        }
        var stored = await StoredRuleAsync(seeded.Id);
        Assert.Equal(("api.example.com", NetworkListKind.Whitelist, (Guid?)null), (stored.Host, stored.ListKind, stored.AiProviderId));
    }

    [Fact]
    public async Task The_unique_index_refuses_moving_a_rule_onto_another_rules_kind_host_and_scope()
    {
        var ct = TestContext.Current.CancellationToken;
        var provider = await SeedProviderAsync();
        await SeedRuleAsync("a.example.com", NetworkListKind.Whitelist, provider);
        var b = await SeedRuleAsync("b.example.com", NetworkListKind.Whitelist, provider);

        await Assert.ThrowsAsync<DbUpdateException>(() => _db.Network.UpdateEntryAsync(b.Id, "a.example.com", NetworkListKind.Whitelist, provider, ct));
    }

    [Fact]
    public async Task The_store_replaces_host_kind_and_scope_keeps_id_and_created_at_and_knows_no_unknown_id()
    {
        var ct = TestContext.Current.CancellationToken;
        var provider = await SeedProviderAsync();
        var seeded = await SeedRuleAsync();
        var before = await StoredRuleAsync(seeded.Id);

        var updated = await _db.Network.UpdateEntryAsync(seeded.Id, "new.example.com", NetworkListKind.Blacklist, provider, ct);

        Assert.NotNull(updated);
        var stored = await StoredRuleAsync(seeded.Id);
        Assert.Equal(("new.example.com", NetworkListKind.Blacklist, (Guid?)provider, before.CreatedAt), (stored.Host, stored.ListKind, stored.AiProviderId, stored.CreatedAt));
        Assert.Null(await _db.Network.UpdateEntryAsync(Guid.NewGuid(), "x.example.com", NetworkListKind.Whitelist, null, ct));
    }
}
