namespace ILD.Core.Services.Implementations;

/// <summary>
/// Which running service has each <c>hostname</c> of <c>ild.config.json</c>: the first to launch with a name keeps it
/// until its claim is disposed. Held in memory, so every name is free after a restart.
/// </summary>
internal sealed class PreviewHostnames(bool enabled)
{
    private readonly object _lock = new();
    private readonly Dictionary<string, Claim> _held = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// What a launch of <paramref name="service"/> got of the name it asks for: the name, or who has it. Null when it
    /// asks for none, or names are off because no preview proxy serves them.
    /// </summary>
    public Claim? TryAcquire(PreviewServiceConfig service, PreviewRuntime runtime)
    {
        if (!enabled || service.Hostname is not { } name)
            return null;

        lock (_lock)
        {
            var claim = new Claim(this, name, runtime.WorktreePath, service.Name, runtime.WorkItemId, _held.GetValueOrDefault(name));
            _held.TryAdd(name, claim);
            return claim;
        }
    }

    public Claim? HolderOf(string name)
    {
        lock (_lock)
            return _held.GetValueOrDefault(name);
    }

    internal sealed class Claim(
        PreviewHostnames names, string name, string worktreePath, string serviceName, string? workItemId, Claim? holder) : IDisposable
    {
        public string Name { get; } = name;
        public string WorktreePath { get; } = worktreePath;
        public string ServiceName { get; } = serviceName;
        public string? WorkItemId { get; } = workItemId;

        /// <summary>The work item that had the name when this launch asked for it; null when the launch got it.</summary>
        public string? TakenBy { get; } = holder?.WorkItemId;

        public bool IsHeld => ReferenceEquals(names.HolderOf(Name), this);

        public void Dispose()
        {
            lock (names._lock)
            {
                if (IsHeld)
                    names._held.Remove(Name);
            }
        }
    }
}
