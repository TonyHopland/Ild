using ILD.Core.Services;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Tests.Fakes;

internal static class WorkItemServerClients
{
    /// <summary>The real client of an ILD that has <paramref name="repositories"/>, each with the clone URL given.</summary>
    public static WorkItemServerClient Over(HttpClient http, params (Guid Id, string CloneUrl)[] repositories)
        => new(http, new ServiceCollection()
            .AddSingleton<IRepositoryAddressBook>(new FixedAddressBook(repositories))
            .AddSingleton<ILocalNameBook>(new EveryItemHasALoop())
            .BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());

    private sealed class FixedAddressBook((Guid Id, string CloneUrl)[] repositories) : IRepositoryAddressBook
    {
        public Task<RepositoryAddresses> ReadAsync(CancellationToken ct = default)
            => Task.FromResult(new RepositoryAddresses(repositories.Select(r => (r.Id, r.CloneUrl, (IReadOnlyList<string>)[]))));
    }
}

/// <summary>Gives every repository of the database an address of its own, whatever clone URL the test gave it.</summary>
internal sealed class AddressPerRepository(TestDb db) : IRepositoryAddressBook
{
    public static string Of(Guid repositoryId) => $"example.com/{repositoryId}";

    public Task<RepositoryAddresses> ReadAsync(CancellationToken ct = default)
        => Task.FromResult(new RepositoryAddresses(
            db.Context.Repositories.Select(r => r.Id).ToList().Select(id => (id, "https://" + Of(id), (IReadOnlyList<string>)[]))));
}
