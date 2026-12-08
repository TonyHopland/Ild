using ILD.Data.DTOs;

namespace ILD.Core.Services.Interfaces;

/// <summary>
/// Reads one loop run as a <see cref="LoopRunDigest"/>, from stored data only: the
/// pull request comes from the run's last PR snapshot, never from the forge.
/// </summary>
public interface ILoopRunDigestService
{
    /// <summary>The run's digest, or null when no such run exists. With <paramref name="fullText"/>, feedback texts and the human-feedback reason are not cut at the usual length.</summary>
    Task<LoopRunDigest?> GetAsync(Guid runId, bool fullText = false, CancellationToken cancellationToken = default);
}
