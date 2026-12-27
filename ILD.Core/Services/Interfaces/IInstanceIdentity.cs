namespace ILD.Core.Services.Interfaces;

/// <summary>
/// Who this ILD is to the WorkItem Server and to the other ILDs on its board. Sent with every call to the server; a
/// claim on a work item belongs to <see cref="Id"/>.
/// </summary>
public interface IInstanceIdentity
{
    /// <summary>Kept in the data folder and never in the database, so a copied database does not make two ILDs one.</summary>
    Guid Id { get; }

    /// <summary>What people see on every ILD, such as "Gaming PC".</summary>
    string Name { get; }

    /// <summary>The name comes from <c>ILD_INSTANCE_NAME</c>, so Settings cannot change it.</summary>
    bool NameIsFromEnvironment { get; }

    /// <summary>Where people reach this ILD (<c>ILD_PUBLIC_URL</c>), or null when that is not set.</summary>
    string? Url { get; }

    /// <summary>Reads the name stored in Settings again, after it was saved or the database was restored.</summary>
    Task RefreshNameAsync(CancellationToken ct = default);
}
