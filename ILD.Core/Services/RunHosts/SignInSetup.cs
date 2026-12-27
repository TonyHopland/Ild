using ILD.Data.Enums;

namespace ILD.Core.Services.RunHosts;

/// <summary>What a CLI opened to change its settings is started with, beyond what a sign-in has.</summary>
/// <param name="Files">Written into the CLI's home before it starts, by name relative to it.</param>
/// <param name="ReadOnlyFiles">Those of <paramref name="Files"/> the CLI may read and not change.</param>
/// <param name="Environment">A null value unsets.</param>
/// <param name="ProviderId">Whose egress rules the CLI's connections are held to.</param>
/// <param name="Mode">The network mode, as for an agent's launch.</param>
public sealed record SignInSetup(
    IReadOnlyDictionary<string, string> Files,
    IReadOnlyCollection<string> ReadOnlyFiles,
    IReadOnlyDictionary<string, string?> Environment,
    Guid ProviderId,
    NetworkMode Mode);

/// <summary>What of a CLI's home was read back.</summary>
/// <param name="Files">The content of each listed file that is there.</param>
/// <param name="Unreadable">Listed files that are there and were not read: a link, not a regular file, or too large.</param>
/// <param name="Entries">What the listed folders hold, by name relative to the home.</param>
public sealed record HomeSnapshot(
    IReadOnlyDictionary<string, string> Files,
    IReadOnlyList<string> Unreadable,
    IReadOnlyList<string> Entries);
