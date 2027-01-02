using System.Text.Json;
using System.Text.RegularExpressions;

namespace ILD.Core.Services.Implementations.Adapters;

/// <summary>
/// The versions of an agent where runs are in containers or pods: ILD keeps no install of its own there, only this record in
/// <c>{dataRoot}/agents/{key}/versions.json</c>, and the toolchain store holds the installs. An installation that still has
/// ILD's own installs (<see cref="ManagedAgentInstall"/>) has the record made from them at its first read.
/// </summary>
/// <param name="Selected">The version runs, chats and sign-ins get.</param>
/// <param name="Previous">The version a rollback returns to.</param>
/// <param name="Held">The version a rollback left, which auto-update must get past.</param>
/// <param name="ManifestUrl">Where a release agent's builds are read from; null for an npm agent.</param>
public sealed partial record ManagedAgentVersions(string? Selected = null, string? Previous = null, string? Held = null, string? ManifestUrl = null)
{
    private static readonly Lock Gate = new();

    public static string FileOf(string dataRoot, ManagedAgent agent)
        => Path.Combine(ManagedAgentInstall.AgentRoot(dataRoot, agent), "versions.json");

    /// <summary>Whether <paramref name="version"/> is a version number, which is all a record may name: it becomes a folder in the store.</summary>
    public static bool IsVersion(string? version) => version is not null && Exact().IsMatch(version);

    /// <summary><see cref="Selected"/>, unless it is older than ILD can launch: that one counts as not installed, so it gets replaced.</summary>
    public string? Launchable(ManagedAgent agent)
        => Selected is not null && agent.MinimumVersion is { } minimum && ManagedAgentService.IsNewer(minimum, Selected) ? null : Selected;

    /// <summary>The record of <paramref name="agent"/>; empty when there is none.</summary>
    /// <exception cref="InvalidOperationException">It cannot be read, which is not the same as there being none.</exception>
    public static ManagedAgentVersions Read(string dataRoot, ManagedAgent agent)
    {
        lock (Gate) return Load(dataRoot, agent);
    }

    /// <summary>Replaces the record with what <paramref name="change"/> makes of it.</summary>
    /// <exception cref="InvalidOperationException">The record cannot be read, so it is left as it is.</exception>
    public static void Change(string dataRoot, ManagedAgent agent, Func<ManagedAgentVersions, ManagedAgentVersions> change)
    {
        lock (Gate)
        {
            var before = Load(dataRoot, agent);
            var after = change(before);
            if (after != before) Write(dataRoot, agent, after);
        }
    }

    private static ManagedAgentVersions Load(string dataRoot, ManagedAgent agent)
    {
        var file = FileOf(dataRoot, agent);
        try
        {
            if (ManagedAgentInstall.ReadIfThere(file) is not { } json) return TakeOver(dataRoot, agent);
            var saved = JsonSerializer.Deserialize<ManagedAgentVersions>(json) ?? new();
            return new(Valid(saved.Selected), Valid(saved.Previous), Valid(saved.Held), saved.ManifestUrl);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new InvalidOperationException($"ILD cannot read which versions of {agent.DisplayName} it selected ({file}): {ex.Message}", ex);
        }
    }

    private static string? Valid(string? version) => IsVersion(version) ? version : null;

    // From the installs ILD made itself: the active one, the one a rollback returned to and the held version.
    private static ManagedAgentVersions TakeOver(string dataRoot, ManagedAgent agent)
    {
        var pointer = ManagedAgentInstall.ReadIfThere(ManagedAgentInstall.PointerFile(dataRoot, agent))?.Trim();
        var heldMarker = ManagedAgentInstall.ReadIfThere(ManagedAgentInstall.HeldFile(dataRoot, agent));
        if (pointer is null && heldMarker is null) return new();

        // The ids are checked as plain folder names before they become paths.
        string? Folder(string? id) => id is { Length: > 0 } && id is not "." and not ".." && Path.GetFileName(id) == id
            ? ManagedAgentInstall.VersionDir(dataRoot, agent, id)
            : null;
        var current = Folder(pointer);
        var previousMarker = ManagedAgentInstall.ReadIfThere(ManagedAgentInstall.PreviousFile(dataRoot, agent));
        var previous = Folder(previousMarker is null ? null : ManagedAgentInstall.Text(previousMarker, "VersionId"));

        var selected = current is null ? null : Valid(ManagedAgentInstall.VersionRecordedIn(current, agent));
        var before = previous is null ? null : Valid(ManagedAgentInstall.VersionRecordedIn(previous, agent));
        var held = heldMarker is null ? null : Valid(ManagedAgentInstall.Text(heldMarker, "Version"));
        var manifestUrl = current is not null && agent.Release is not null && ManagedAgentInstall.ReadIfThere(ManagedAgentInstall.ReleaseRecordIn(current)) is { } release
            ? ManagedAgentInstall.Text(release, "manifestUrl")
            : null;
        var record = new ManagedAgentVersions(selected, before == selected ? null : before, held, manifestUrl);
        // An install that does not say its version is kept: a saved record has ILD's old installs deleted.
        if (!string.IsNullOrEmpty(pointer) && selected is null) return record;
        try
        {
            Write(dataRoot, agent, record);
        }
        // Not saved, so the old installs stay and the next read tries again.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return record;
    }

    private static void Write(string dataRoot, ManagedAgent agent, ManagedAgentVersions record)
        => ManagedAgentInstall.WriteFileAtomically(FileOf(dataRoot, agent), JsonSerializer.Serialize(record));

    [GeneratedRegex(@"^[0-9]+\.[0-9]+\.[0-9]+([-+][0-9A-Za-z.-]+)?$")]
    private static partial Regex Exact();
}
