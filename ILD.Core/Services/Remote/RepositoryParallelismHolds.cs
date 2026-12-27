namespace ILD.Core.Services.Remote;

/// <summary>
/// Why a Ready work item was not claimed: its repository already had
/// <see cref="InProgress"/> items holding slots against a limit of <see cref="Limit"/>.
/// </summary>
public sealed record RepositoryParallelismHold(int InProgress, int Limit);

/// <summary>The Ready work items held back by their repository's parallelism limit.</summary>
public sealed class RepositoryParallelismHolds : SchedulerHolds<RepositoryParallelismHold>;
