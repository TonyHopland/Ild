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

/// <summary>What the repository settings accept as a repository's addresses, and which repositories an address then names.</summary>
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

    private async Task<Repository> StoredAsync(string name, string cloneUrl, params string[] others)
    {
        var repository = new Repository { Id = Guid.NewGuid(), Name = name, CloneUrl = cloneUrl, RemoteProviderId = _provider.Id, OtherAddresses = [.. others] };
        await using var db = _db.Fresh();
        db.Repositories.Add(repository);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return repository;
    }

    /// <summary>Creates a repository, or saves <paramref name="existing"/>, on a context of its own as each request has.</summary>
    private async Task<(int? Status, JsonElement Body)> SaveAsync(Repository? existing, string cloneUrl, List<string>? others = null, string name = "repo")
    {
        await using var db = _db.Fresh();
        var controller = new RepositoriesController(
            Mock.Of<IRepositoryManager>(), db, Mock.Of<IConnectionTester>(), new RepositoryAddressBook(db),
            _notifier.Object, _scheduler.Object);
        var request = new RepositorySaveRequest { Name = name, CloneUrl = cloneUrl, OtherAddresses = others, RemoteProviderId = _provider.Id.ToString() };
        var result = Assert.IsAssignableFrom<ObjectResult>(
            existing is null ? await controller.Create(request) : await controller.Update(existing.Id.ToString(), request));
        return (result.StatusCode, JsonSerializer.SerializeToElement(result.Value, JsonSerializerOptions.Web));
    }

    private static string?[] Others(JsonElement body) => body.GetProperty("otherAddresses").EnumerateArray().Select(a => a.GetString()).ToArray();

    [Fact]
    public async Task Other_addresses_are_normalised_kept_when_left_out_and_never_repeat_the_repositorys_own()
    {
        var (status, created) = await SaveAsync(
            null, "https://forge.example/o/new.git", ["git@old.example:O/Repo.git", " ", "old.example/o/repo", "forge.example/o/new"]);

        Assert.Equal(201, status);
        Assert.Equal("forge.example/o/new", created.GetProperty("address").GetString());
        Assert.Equal(["old.example/o/repo"], Others(created));

        await using var db = _db.Fresh();
        var stored = db.Repositories.Single();
        Assert.Equal(["old.example/o/repo"], Others((await SaveAsync(stored, stored.CloneUrl)).Body));
        Assert.Empty(Others((await SaveAsync(stored, "https://old.example/o/repo")).Body));
    }

    [Fact]
    public async Task Boards_and_the_scheduler_hear_of_changed_addresses_and_of_no_other_save()
    {
        var repository = await StoredAsync("repo", "https://forge.example/o/repo");

        await SaveAsync(repository, repository.CloneUrl, name: "renamed");
        _notifier.VerifyNoOtherCalls();
        _scheduler.VerifyNoOtherCalls();
        await SaveAsync(repository, repository.CloneUrl, ["old.example/o/repo"]);

        _notifier.Verify(n => n.WorkItemBoardReorderedAsync(null), Times.Once);
        _scheduler.Verify(s => s.Pulse(), Times.Once);
    }

    [Fact]
    public async Task A_url_that_gives_no_address_is_refused_as_the_clone_url_and_as_another_address()
    {
        Assert.Equal(400, (await SaveAsync(null, "https://forge.example")).Status);

        var (status, body) = await SaveAsync(null, "https://forge.example/o/repo", ["/srv/git/repo"]);

        Assert.Equal(400, status);
        Assert.Contains("/srv/git/repo", body.GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("https://forge.example/o/taken", null)]
    [InlineData("https://forge.example/o/former", null)]
    [InlineData("https://forge.example/o/repo", "git@forge.example:o/taken.git")]
    public async Task An_address_another_repository_goes_by_is_refused_naming_it(string cloneUrl, string? other)
    {
        await StoredAsync("Holder", "https://forge.example/O/Taken.git", "forge.example/o/former");
        var repository = await StoredAsync("Mine", "https://forge.example/o/mine");
        List<string>? others = other is null ? null : [other];

        foreach (var existing in new[] { null, repository })
        {
            var (status, body) = await SaveAsync(existing, cloneUrl, others);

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

        var (status, body) = await SaveAsync(repository, cloneUrl, [], name: "Renamed");

        Assert.Equal(200, status);
        Assert.Equal("Renamed", body.GetProperty("name").GetString());
    }

    [Fact]
    public async Task The_address_book_finds_every_repository_an_address_names_by_its_own_or_another_address()
    {
        var moved = await StoredAsync("Moved", "https://forge.example/o/new", "old.example/o/repo");
        var twin = await StoredAsync("Twin", "git@old.example:o/repo.git");
        var local = await StoredAsync("Local", "/srv/git/repo");

        await using var db = _db.Fresh();
        var addresses = await new RepositoryAddressBook(db).ReadAsync(TestContext.Current.CancellationToken);

        Assert.Equal([moved.Id], addresses.Matches("forge.example/o/new"));
        Assert.Equal(new[] { moved.Id, twin.Id }.Order(), addresses.Matches("old.example/o/repo").Order());
        Assert.Empty(addresses.Matches("forge.example/o/unknown"));
        Assert.Empty(addresses.Matches(null));
        Assert.Equal("old.example/o/repo", addresses.AddressOf(twin.Id));
        Assert.Null(addresses.AddressOf(local.Id));
    }
}
