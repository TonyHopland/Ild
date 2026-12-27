using ILD.Data.Enums;
using System.Text.Json;
using ILD.Api.Contracts;
using ILD.Api.Controllers;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Tests.Fakes;
using Microsoft.AspNetCore.Mvc;
using Moq;

namespace ILD.Tests;

/// <summary>Saving a repository carries its default work item permissions in the same call (ADR-0047).</summary>
public sealed class RepositoryDefaultPermissionsSaveTests : IDisposable
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private const string AllAllowJson = """{"openPr":"allow","merge":"allow","prComments":"allow","issueComments":"allow","createWorkItems":"allow"}""";

    private readonly TestDb _db = new();
    private readonly RemoteProvider _provider = new() { Id = Guid.NewGuid(), Name = "r", Type = "Forgejo", Url = "https://example" };

    public RepositoryDefaultPermissionsSaveTests()
    {
        _db.Context.RemoteProviders.Add(_provider);
        _db.Context.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    private RepositoriesController Repositories() => TestActors.SignedIn(
        new RepositoriesController(new Mock<IRepositoryManager>().Object, _db.Context, new Mock<IConnectionTester>().Object, new RepositoryAddressBook(_db.Context),
            new NoopWorkItemNotifier(), Mock.Of<IWorkItemScheduler>(), Mock.Of<IIssueTracker>()));

    private RepositorySaveRequest Save(string? permissionsJson, string name = "repo")
    {
        var permissions = permissionsJson is null ? "null" : permissionsJson;
        return JsonSerializer.Deserialize<RepositorySaveRequest>(
            $$"""{"name":"{{name}}","cloneUrl":"https://example/repo.git","remoteProviderId":"{{_provider.Id}}","defaultWorkItemPermissions":{{permissions}}}""", Web)!;
    }

    [Fact]
    public async Task Creating_a_repository_stores_the_default_permissions_sent_with_it()
    {
        var created = Assert.IsType<CreatedAtActionResult>(await Repositories().Create(Save(AllAllowJson)));

        var response = JsonSerializer.SerializeToElement(created.Value, Web);
        Assert.Equal("allow", response.GetProperty("defaultWorkItemPermissions").GetProperty("merge").GetString());
        await using var fresh = _db.Fresh();
        Assert.Equal(WorkItemPermissionState.Allow, fresh.Repositories.Single().DefaultWorkItemPermissions.Merge);
    }

    [Fact]
    public async Task Creating_a_repository_without_them_keeps_the_built_in_defaults()
    {
        Assert.IsType<CreatedAtActionResult>(await Repositories().Create(Save(null)));

        await using var fresh = _db.Fresh();
        Assert.Equal(WorkItemPermissionState.Ask, fresh.Repositories.Single().DefaultWorkItemPermissions.Merge);
    }

    [Fact]
    public async Task Updating_a_repository_changes_the_default_permissions_with_it_and_an_incomplete_set_changes_nothing()
    {
        var created = Assert.IsType<CreatedAtActionResult>(await Repositories().Create(Save(null)));
        var id = JsonSerializer.SerializeToElement(created.Value, Web).GetProperty("id").GetGuid().ToString();

        var refused = await Repositories().Update(id, Save("""{"merge":"allow"}""", "renamed"));

        Assert.IsType<BadRequestObjectResult>(refused);
        await using (var unchanged = _db.Fresh())
        {
            var repo = unchanged.Repositories.Single();
            Assert.Equal("repo", repo.Name);
            Assert.Equal(WorkItemPermissionState.Ask, repo.DefaultWorkItemPermissions.Merge);
        }

        Assert.IsType<OkObjectResult>(await Repositories().Update(id, Save(AllAllowJson, "renamed")));
        await using var fresh = _db.Fresh();
        Assert.Equal("renamed", fresh.Repositories.Single().Name);
        Assert.Equal(WorkItemPermissionState.Allow, fresh.Repositories.Single().DefaultWorkItemPermissions.Merge);
    }
}
