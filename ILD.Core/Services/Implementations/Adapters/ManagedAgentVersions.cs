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

    /// <summary>The record of <paramref name="agent"/>; empty when there is none or it cannot be read just now.</summary>
    public static ManagedAgentVersions Read(string dataRoot, ManagedAgent agent)
    {
        lock (Gate)
        {
            try
            {
                return Load(dataRoot, agent);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new();
            }
        }
    }

    /// <summary>Replaces the record with what <paramref name="change"/> makes of it.</summary>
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
        if (!File.Exists(file)) return TakeOver(dataRoot, agent);
        try
        {
            var saved = JsonSerializer.Deserialize<ManagedAgentVersions>(File.ReadAllText(file)) ?? new();
            return new(Valid(saved.Selected), Valid(saved.Previous), Valid(saved.Held), saved.ManifestUrl);
        }
        catch (JsonException)
        {
            return new();
        }
    }

    private static string? Valid(string? version) => IsVersion(version) ? version : null;

    // From the installs ILD made itself: the active one, the one a rollback returned to and the held version.
    private static ManagedAgentVersions TakeOver(string dataRoot, ManagedAgent agent)
    {
        var pointer = ManagedAgentInstall.PointerFile(dataRoot, agent);
        var heldFile = ManagedAgentInstall.HeldFile(dataRoot, agent);
        if (!File.Exists(pointer) && !File.Exists(heldFile)) return new();

        // The ids are checked as plain folder names before they become paths.
        string? Folder(string? id) => id is { Length: > 0 } && id is not "." and not ".." && Path.GetFileName(id) == id
            ? ManagedAgentInstall.VersionDir(dataRoot, agent, id)
            : null;
        var current = Folder(File.Exists(pointer) ? File.ReadAllText(pointer).Trim() : null);
        var previousMarker = ManagedAgentInstall.PreviousFile(dataRoot, agent);
        var previous = Folder(File.Exists(previousMarker) ? ManagedAgentInstall.Text(File.ReadAllText(previousMarker), "VersionId") : null);

        var selected = current is null ? null : Valid(ManagedAgentInstall.VersionRecordedIn(current, agent));
        var before = previous is null ? null : Valid(ManagedAgentInstall.VersionRecordedIn(previous, agent));
        var held = File.Exists(heldFile) ? Valid(ManagedAgentInstall.Text(File.ReadAllText(heldFile), "Version")) : null;
        var manifestUrl = current is not null && agent.Release is not null && File.Exists(ManagedAgentInstall.ReleaseRecordIn(current))
            ? ManagedAgentInstall.Text(File.ReadAllText(ManagedAgentInstall.ReleaseRecordIn(current)), "manifestUrl")
            : null;
        var record = new ManagedAgentVersions(selected, before == selected ? null : before, held, manifestUrl);
        try
        {
            Write(dataRoot, agent, record);
        }
        // Not saved, so the old installs stay and the next read tries again.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return record;
    }

    private static void Write(string dataRoot, ManagedAgent agent, ManagedAgentVersions record)
    {
        var file = FileOf(dataRoot, agent);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temporary = $"{file}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(record));
        File.Move(temporary, file, overwrite: true);
    }

    [GeneratedRegex(@"^[0-9]+\.[0-9]+\.[0-9]+([-+][0-9A-Za-z.-]+)?$")]
    private static partial Regex Exact();
}
