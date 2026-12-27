namespace ILD.Core.Services.Interfaces;

public interface IRepositoryAddressBook
{
    Task<RepositoryAddresses> ReadAsync(CancellationToken ct = default);
}
