using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Network;

namespace ILD.Core.Services.RunHosts.Isolated;

/// <summary>What ILD gives an isolated run host when it makes it, besides its settings. Each is null where the host has none.</summary>
public sealed record ExecRunHostServices
{
    /// <summary>The declared forwards, read when a command or terminal starts in a run or chat.</summary>
    public Func<CancellationToken, Task<IReadOnlyList<RunForward>>>? Forwards { get; init; }

    /// <summary>The installed versions of the tools listed in Settings, which every run and chat mounts.</summary>
    public Func<CancellationToken, Task<IReadOnlyList<Tools.RunUserTool>>>? InstalledUserTools { get; init; }

    /// <summary>The installs of listed tools this ILD no longer wants, removed also with pruning off.</summary>
    public Tools.IRetiredInstalls? RetiredUserTools { get; init; }

    /// <summary>Where what the store holds is saved, for Settings → Tools.</summary>
    public Tools.IStoreHoldings? StoreHoldings { get; init; }

    /// <summary>What a person saved on Settings → Tools.</summary>
    public Func<CancellationToken, Task<SavedToolSettings>>? SavedToolSettings { get; init; }

    /// <summary>The identity a person set for a run in a repository, read as its environment is made; null is the host's own.</summary>
    public Func<Guid, CancellationToken, Task<CommitIdentity?>>? CommitIdentity { get; init; }

    /// <summary>Checks, from the first environment made, that the network leaves no way out but the proxy.</summary>
    public NetworkEnforcementProbe? Probe { get; init; }

    /// <summary>What the egress proxy refused each toolchain installer, to name in a failed install.</summary>
    public InstallerRefusals? Refusals { get; init; }

    /// <summary>The agent installs under way.</summary>
    public AgentInstallsUnderWay? Installs { get; init; }

    /// <summary>Where the preview data repositories keep between runs is stored.</summary>
    public PreviewDataStore? PreviewData { get; init; }
}
