using ILD.Data.Entities;

namespace ILD.Core.Services.Interfaces;

/// <summary>Deletes a loop run: its local git state, its pending requests and its row.</summary>
public interface IRunDeleter
{
    /// <summary>Who may delete the run, and stopping it first, are the caller's to see to.</summary>
    Task<RunDeletion> DeleteAsync(LoopRun run, CancellationToken ct = default);
}

public enum RunDeletion
{
    Deleted,

    /// <summary>The run's files could not be removed, so it was kept for a later try.</summary>
    FilesLeft,

    /// <summary>There was no run to delete: its row is gone, or it is Running again, which is not deleted.</summary>
    NotFound,
}
