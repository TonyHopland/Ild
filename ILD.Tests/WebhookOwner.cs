using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Moq;

namespace ILD.Tests;

/// <summary>The provider a delivery proved itself to, owning the repository of each run that names <see cref="RepositoryId"/>.</summary>
internal static class WebhookOwner
{
    public static readonly Guid RepositoryId = Guid.NewGuid();

    public static readonly IReadOnlyCollection<Guid> SignedBy = [Guid.NewGuid()];

    public static readonly IProviderStore Store = Mock.Of<IProviderStore>(s =>
        s.GetRepositoryByIdAsync(RepositoryId) == Task.FromResult<Repository?>(new Repository { Id = RepositoryId, RemoteProviderId = SignedBy.Single() }));
}
