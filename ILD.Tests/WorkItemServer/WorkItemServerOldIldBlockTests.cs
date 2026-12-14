using ILD.Core.Services.Remote;
using ILD.WorkItemServer;
using ILD.WorkItemServer.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Tests.WorkItemServer;

/// <summary>An item whose Ild block was written before ADR-0051 (it holds <c>edit</c> and no <c>createWorkItems</c>) reads and saves through the server and ILD's client.</summary>
public sealed class WorkItemServerOldIldBlockTests : IClassFixture<WorkItemServerOldIldBlockTests.Server>
{
    private const string ApiKey = "old-block-key";
    private const string OldBlock = """{"version":1,"permissions":{"openPr":"allow","merge":"ask","prComments":"allow","issueComments":"ask","edit":"ask"}}""";

    public sealed class Server() : WorkItemServerFactory(ApiKey)
    {
        public string Seed(string ildJson)
        {
            using var scope = Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<WorkItemServerDbContext>();
            var item = new WorkItem
            {
                Id = "wi-" + Guid.NewGuid().ToString("N")[..8],
                Title = "old",
                IldJson = ildJson,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            };
            db.WorkItems.Add(item);
            db.SaveChanges();
            return item.Id;
        }
    }

    private readonly Server _server;
    private readonly WorkItemServerClient _client;
    private readonly WorkItemServerOptions _opts = new() { BaseUrl = "http://localhost", ApiKey = ApiKey };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public WorkItemServerOldIldBlockTests(Server server)
    {
        _server = server;
        _client = new WorkItemServerClient(server.CreateClient());
    }

    [Fact]
    public async Task An_old_block_reads_through_get_and_list_with_Create_on_Allow_and_no_edit()
    {
        var id = _server.Seed(OldBlock);

        var got = await _client.GetAsync(_opts, id, Ct);
        var listed = (await _client.ListAsync(_opts, null, null, Ct)).Single(w => w.Id == id);

        foreach (var permissions in new[] { got!.Ild!.Permissions!, listed.Ild!.Permissions! })
        {
            Assert.Equal(RemoteWorkItemPermissionState.Allow, permissions.CreateWorkItems);
            Assert.Equal(RemoteWorkItemPermissionState.Ask, permissions.Merge);
            Assert.Null(permissions.Extra);
        }
    }

    [Fact]
    public async Task A_block_stored_with_createWorkItems_null_reads_as_Allow_on_the_client()
    {
        var id = _server.Seed("""{"version":1,"permissions":{"openPr":null,"merge":null,"prComments":"ask","issueComments":null,"createWorkItems":null}}""");

        var permissions = (await _client.GetAsync(_opts, id, Ct))!.Ild!.Permissions!;

        Assert.Equal(RemoteWorkItemPermissionState.Allow, permissions.CreateWorkItems);
        Assert.Equal(RemoteWorkItemPermissionState.Allow, permissions.OpenPr);
        Assert.Equal(RemoteWorkItemPermissionState.Ask, permissions.Merge);
        Assert.Equal(RemoteWorkItemPermissionState.Ask, permissions.PrComments);
    }

    [Fact]
    public void The_client_reads_a_null_permission_as_its_default()
    {
        var read = System.Text.Json.JsonSerializer.Deserialize<RemoteWorkItemPermissions>(
            """{"openPr":null,"merge":null,"prComments":null,"issueComments":null,"createWorkItems":null}""",
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

        Assert.Equal(RemoteWorkItemPermissionState.Allow, read.OpenPr);
        Assert.Equal(RemoteWorkItemPermissionState.Ask, read.Merge);
        Assert.Equal(RemoteWorkItemPermissionState.Allow, read.PrComments);
        Assert.Equal(RemoteWorkItemPermissionState.Ask, read.IssueComments);
        Assert.Equal(RemoteWorkItemPermissionState.Allow, read.CreateWorkItems);
    }

    [Theory]
    [InlineData(OldBlock)]
    [InlineData("""{ "permissions": { "issueComments": "ask", "prComments": "allow", "merge": "ask", "openPr": "allow", "edit": "ask" }, "version": 1 }""")]
    [InlineData("""{"version":1,"permissions":{"openPr":"allow","merge":"ask","prComments":"allow","issueComments":"ask","createWorkItems":"allow"}}""")]
    public async Task A_save_compares_the_meaning_of_the_stored_block_not_its_text(string stored)
    {
        var id = _server.Seed(stored);
        var current = (await _client.GetAsync(_opts, id, Ct))!.Ild!;
        var next = new RemoteIldBlock
        {
            Version = RemoteIldBlock.CurrentVersion,
            Permissions = new RemoteWorkItemPermissions
            {
                OpenPr = current.Permissions!.OpenPr, Merge = RemoteWorkItemPermissionState.Allow, PrComments = current.Permissions.PrComments,
                IssueComments = current.Permissions.IssueComments, CreateWorkItems = current.Permissions.CreateWorkItems,
            },
        };

        var saved = await _client.UpdateAsync(_opts, id, new RemoteUpdateWorkItemRequest { Ild = next, ExpectedIld = current }, TestActors.Human, Ct);

        Assert.Equal(RemoteWorkItemPermissionState.Allow, saved!.Ild!.Permissions!.Merge);
        Assert.Equal(RemoteIldBlock.CurrentVersion, saved.Ild.Version);
    }

    [Fact]
    public async Task A_save_whose_expected_values_really_differ_still_conflicts()
    {
        var id = _server.Seed(OldBlock);
        var current = (await _client.GetAsync(_opts, id, Ct))!.Ild!;
        var wrong = new RemoteIldBlock { Version = 1, Permissions = RemoteWorkItemPermissions.ReadAsDefaults() };
        wrong.Permissions!.Merge = RemoteWorkItemPermissionState.Allow;

        await Assert.ThrowsAsync<WorkItemIldConflictException>(() => _client.UpdateAsync(_opts, id,
            new RemoteUpdateWorkItemRequest { Ild = current, ExpectedIld = wrong }, TestActors.Human, Ct));
    }
}
