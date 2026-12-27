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

/// <summary>What the repository settings accept as a repository's clone URL, and which repositories an address then names.</summary>
public class RepositoryAddressSaveTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly Mock<IWorkItemNotifier> _notifier = new();
    private readonly Mock<IWorkItemScheduler> _scheduler = new();
    private readonly RemoteProvider _provider = new() { Id = Guid.NewGuid(), Name = "forge", Type = "Forgejo", Url = "https://forge.example" };

    public RepositoryAddressSaveTests()
    {
        _db.Context.RemoteProviders.Add(_provider);
        _db.Context.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    private async Task<Repository> StoredAsync(string name, string cloneUrl)
    {
        var repository = new Repository { Id = Guid.NewGuid(), Name = name, CloneUrl = cloneUrl, RemoteProviderId = _provider.Id };
        await using var db = _db.Fresh();
        db.Repositories.Add(repository);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return repository;
    }

    /// <summary>Creates a repository, or saves <paramref name="existing"/>, on a context of its own as each request has.</summary>
    private async Task<(int? Status, JsonElement Body)> SaveAsync(Repository? existing, string cloneUrl, string name = "repo")
    {
        await using var db = _db.Fresh();
        var controller = new RepositoriesController(
            Mock.Of<IRepositoryManager>(), db, Mock.Of<IConnectionTester>(), new RepositoryAddressBook(db),
            _notifier.Object, _scheduler.Object, Mock.Of<IIssueTracker>());
        var request = new RepositorySaveRequest { Name = name, CloneUrl = cloneUrl, RemoteProviderId = _provider.Id.ToString() };
        var result = Assert.IsAssignableFrom<ObjectResult>(
            existing is null ? await controller.Create(request) : await controller.Update(existing.Id.ToString(), request));
        return (result.StatusCode, JsonSerializer.SerializeToElement(result.Value, JsonSerializerOptions.Web));
    }

    [Fact]
    public async Task Boards_and_the_scheduler_hear_of_changed_addresses_and_of_no_other_save()
    {
        var repository = await StoredAsync("repo", "https://forge.example/o/repo");

        await SaveAsync(repository, repository.CloneUrl, name: "renamed");
        _notifier.VerifyNoOtherCalls();
        _scheduler.VerifyNoOtherCalls();
        await SaveAsync(repository, "https://forge.example/o/moved");

        _notifier.Verify(n => n.WorkItemBoardReorderedAsync(null), Times.Once);
        _scheduler.Verify(s => s.Pulse(), Times.Once);
    }

    [Fact]
    public async Task A_url_that_gives_no_address_is_refused_as_the_clone_url()
        => Assert.Equal(400, (await SaveAsync(null, "https://forge.example")).Status);

    [Fact]
    public async Task An_address_another_repository_has_is_refused_naming_it()
    {
        await StoredAsync("Holder", "https://forge.example/O/Taken.git");
        var repository = await StoredAsync("Mine", "https://forge.example/o/mine");

        foreach (var existing in new[] { null, repository })
        {
            var (status, body) = await SaveAsync(existing, "git@forge.example:o/taken.git");

            Assert.Equal(409, status);
            Assert.Contains("'Holder'", body.GetProperty("error").GetString());
        }
    }

    [Theory]
    [InlineData("https://forge.example/o/shared")]
    [InlineData("/srv/git/repo")]
    public async Task A_repository_that_already_breaks_a_rule_can_still_have_its_other_settings_saved(string cloneUrl)
    {
        await StoredAsync("Twin", cloneUrl);
        var repository = await StoredAsync("Mine", cloneUrl);

        var (status, body) = await SaveAsync(repository, cloneUrl, name: "Renamed");

        Assert.Equal(200, status);
        Assert.Equal("Renamed", body.GetProperty("name").GetString());
    }

    [Fact]
    public async Task The_address_book_finds_every_repository_an_address_names()
    {
        var first = await StoredAsync("First", "https://forge.example/o/repo");
        var twin = await StoredAsync("Twin", "git@forge.example:o/repo.git");
        var local = await StoredAsync("Local", "/srv/git/repo");

        await using var db = _db.Fresh();
        var addresses = await new RepositoryAddressBook(db).ReadAsync(TestContext.Current.CancellationToken);

        Assert.Equal(new[] { first.Id, twin.Id }.Order(), addresses.Matches("forge.example/o/repo").Order());
        Assert.Empty(addresses.Matches("forge.example/o/unknown"));
        Assert.Empty(addresses.Matches(null));
        Assert.Equal("forge.example/o/repo", addresses.AddressOf(twin.Id));
        Assert.Null(addresses.AddressOf(local.Id));
    }

    [Fact]
    public async Task The_issue_provider_is_kept_by_a_save_that_does_not_name_it_cleared_by_an_empty_one_and_never_the_codes()
    {
        var backlog = new RemoteProvider { Id = Guid.NewGuid(), Name = "Backlog", Type = "AzureDevOps", Url = "https://dev.azure.com" };
        _db.Context.RemoteProviders.Add(backlog);
        await _db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
        RepositorySaveRequest Save(Guid? provider, string? project, bool clear = false, Guid? code = null) => new()
        {
            Name = "repo", CloneUrl = "https://example.com/o/r.git", RemoteProviderId = (code ?? _provider.Id).ToString(),
            IssueProviderId = clear ? "" : provider?.ToString(), IssueProject = project,
        };
        // Each on a context of its own, as each request has: a refused save leaves nothing behind for the next.
        async Task<IActionResult> SendAsync(string? id, RepositorySaveRequest request)
        {
            await using var db = _db.Fresh();
            var controller = new RepositoriesController(
                Mock.Of<IRepositoryManager>(), db, Mock.Of<IConnectionTester>(), new RepositoryAddressBook(db),
                _notifier.Object, _scheduler.Object, Mock.Of<IIssueTracker>());
            return id is null ? await controller.Create(request) : await controller.Update(id, request);
        }
        (Guid Code, Guid? Issues, string? Project) Stored()
        {
            using var db = _db.Fresh();
            var stored = db.Repositories.Single();
            return (stored.RemoteProviderId, stored.IssueProviderId, stored.IssueProject);
        }
        await SendAsync(null, Save(backlog.Id, " contoso/Backlog "));
        await using var lookup = _db.Fresh();
        var id = lookup.Repositories.Single().Id.ToString();

        await SendAsync(id, Save(null, null));
        Assert.Equal((_provider.Id, backlog.Id, "contoso/Backlog"), Stored());

        Assert.IsType<BadRequestObjectResult>(await SendAsync(id, Save(_provider.Id, "o/r")));
        Assert.IsType<BadRequestObjectResult>(await SendAsync(id, Save(null, null, code: backlog.Id)));
        Assert.IsType<BadRequestObjectResult>(await SendAsync(id, Save(null, null, clear: true, code: Guid.NewGuid())));
        Assert.Equal((_provider.Id, backlog.Id, "contoso/Backlog"), Stored());

        // The code moves to the backlog's provider and leaves the backlog where it was.
        await SendAsync(id, Save(_provider.Id, "o/r", code: backlog.Id));
        Assert.Equal((backlog.Id, _provider.Id, "o/r"), Stored());

        await SendAsync(id, Save(null, null, clear: true));
        Assert.Equal((_provider.Id, null, null), Stored());
    }
}
