namespace ILD.Core.Services.Remote;

/// <summary>
/// Why a Ready work item was not claimed: <see cref="InUse"/> of this instance's
/// <see cref="Limit"/> slots were taken, <see cref="WaitingForPerson"/> of them
/// by items that wait for a person.
/// </summary>
public sealed record ConcurrencyLimitHold(int InUse, int Limit, int WaitingForPerson);

/// <summary>The Ready work items held back by this instance's concurrency limit.</summary>
public sealed class ConcurrencyLimitHolds : SchedulerHolds<ConcurrencyLimitHold>;
