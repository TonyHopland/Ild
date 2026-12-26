namespace ILD.Core.Services.Interfaces;

/// <summary>Reads the names of this ILD's loops and AI agents, afresh on every call.</summary>
public interface ILocalNameBook
{
    Task<LocalNames> ReadAsync(CancellationToken ct = default);
}
