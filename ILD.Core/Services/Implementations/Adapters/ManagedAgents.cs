using System.Text.Json;
namespace ILD.Core.Services.Implementations.Adapters;

/// <summary>
/// A coding agent CLI that ILD can install onto the persistent <c>/data</c>
/// volume and update on demand (see the "Update agent" flow under Settings → Tools).
/// </summary>
/// <param name="Key">Stable url-safe identifier used in API routes and on-disk paths.</param>
/// <param name="DisplayName">Human-facing name shown in the UI.</param>
/// <param name="NpmPackage">npm package installed to provide the binary; null for an agent that is downloaded as a release (<paramref name="Release"/>).</param>
/// <param name="BinaryName">Executable dropped into the package's <c>node_modules/.bin</c>, or into the release install's <c>bin</c>.</param>
/// <param name="Command">
/// Fallback command used to launch the agent when no <c>/data</c> install is
/// present — the bare name, resolved against <c>PATH</c>. Agents are no longer
/// baked into the image, so this resolves only if one was installed separately;
/// otherwise the launch fails until the user installs it from Settings → Tools.
/// </param>
/// <param name="Release">Where a downloaded binary comes from, for an agent that is not an npm package.</param>
/// <param name="MinimumVersion">The oldest version ILD can launch. An install below it (OpenCode 1.x left on <c>/data</c>, say) counts as not installed, so it is replaced instead of launched with arguments it does not know.</param>
public sealed record ManagedAgent(
    string Key,
    string DisplayName,
    string? NpmPackage,
    string BinaryName,
    string Command,
    AgentRelease? Release = null,
    string? MinimumVersion = null);

/// <summary>
/// Where an agent shipped as a binary is downloaded from: a JSON manifest per platform that names the latest
/// <c>version</c>, the archive's <c>url</c> and its <c>sha512</c>.
/// </summary>
/// <param name="ManifestUrl">The manifest's URL, with <c>{platform}</c> standing for the platform name (<c>linux_amd64</c>, <c>darwin_arm64</c>, <c>linux_arm64_musl</c>).</param>
/// <param name="ArchiveEntry">The executable's name inside the <c>.tar.gz</c> archive.</param>
/// <param name="ManifestUrlVariable">The environment variable that replaces <paramref name="ManifestUrl"/> when set.</param>
public sealed record AgentRelease(string ManifestUrl, string ArchiveEntry, string? ManifestUrlVariable = null);

/// <summary>
/// The set of coding agents ILD manages. Pi, OpenCode, Claude Code, GitHub Copilot and
/// Codex are each installed from an npm package; the Antigravity CLI is a binary downloaded
/// from its release manifest. They are not baked
/// into the image: under <c>dotnet run</c> ILD installs them on <c>/data</c> and launches them from there, and in
/// containers and pods the toolchain store installs the versions ILD selects.
/// </summary>
public static class ManagedAgentCatalog
{
    public static readonly ManagedAgent Pi =
        new("pi", "Pi", "@earendil-works/pi-coding-agent", "pi", "pi");

    public static readonly ManagedAgent OpenCode =
        new("opencode", "OpenCode", "@opencode/cli", "opencode", "opencode", MinimumVersion: "2.0.0");

    public static readonly ManagedAgent ClaudeCode =
        new("claude-code", "Claude Code", "@anthropic-ai/claude-code", "claude", "claude");

    public static readonly ManagedAgent Copilot =
        new("copilot", "GitHub Copilot", "@github/copilot", "copilot", "copilot");

    public static readonly ManagedAgent Codex =
        new("codex", "Codex", "@openai/codex", "codex", "codex");

    public static readonly ManagedAgent Agy =
        new("agy", "Antigravity CLI", null, "agy", "agy",
            new AgentRelease(
                "https://antigravity-cli-auto-updater-974169037036.us-central1.run.app/manifests/{platform}.json", "antigravity", "ILD_AGY_RELEASE_MANIFEST_URL"));

    public static readonly IReadOnlyList<ManagedAgent> All = [Pi, OpenCode, ClaudeCode, Copilot, Codex, Agy];

    /// <summary>Look up a managed agent by its <see cref="ManagedAgent.Key"/> (case-insensitive); null when unknown.</summary>
    public static ManagedAgent? Find(string? key)
        => All.FirstOrDefault(a => string.Equals(a.Key, key, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// On-disk layout and launch-path resolution for <see cref="ManagedAgent"/>
/// installs under the persistent data volume. Each agent lives at
/// <c>{dataRoot}/agents/{key}/</c> with one or more installs (npm, or a downloaded release) under
/// <c>versions/{versionId}/</c> and a plain-text <c>current</c> pointer file
/// naming the active version. Swapping the active version is a single atomic
/// rename of the pointer file, so a half-finished install never breaks the live
/// agent (the pointer still names the previous, working version).
/// </summary>
public static class ManagedAgentInstall
{
    /// <summary>Directory under the data root holding every agent's installs.</summary>
    public const string InstallsDirectory = "agents";

    /// <summary>Root directory holding every managed-agent install for an agent.</summary>
    public static string AgentRoot(string dataRoot, ManagedAgent agent)
        => Path.Combine(dataRoot, InstallsDirectory, agent.Key);

    /// <summary>Directory under which each versioned npm install lives.</summary>
    public static string VersionsRoot(string dataRoot, ManagedAgent agent)
        => Path.Combine(AgentRoot(dataRoot, agent), "versions");

    /// <summary>Directory for a specific install (its npm <c>--prefix</c>).</summary>
    public static string VersionDir(string dataRoot, ManagedAgent agent, string versionId)
        => Path.Combine(VersionsRoot(dataRoot, agent), versionId);

    /// <summary>Plain-text pointer file naming the active version id.</summary>
    public static string PointerFile(string dataRoot, ManagedAgent agent)
        => Path.Combine(AgentRoot(dataRoot, agent), "current");

    /// <summary>
    /// Marker naming the install a rollback would switch back to: the version that was active
    /// before the last swap. Absent when there is none.
    /// </summary>
    public static string PreviousFile(string dataRoot, ManagedAgent agent)
        => Path.Combine(AgentRoot(dataRoot, agent), "previous");

    /// <summary>
    /// Marker holding the version a rollback left. While it exists, auto-update installs only
    /// a version newer than that one.
    /// </summary>
    public static string HeldFile(string dataRoot, ManagedAgent agent)
        => Path.Combine(AgentRoot(dataRoot, agent), "held");

    /// <summary>The agent binary inside a given install directory.</summary>
    public static string BinaryIn(string versionDir, ManagedAgent agent)
        => agent.Release is null
            ? Path.Combine(versionDir, "node_modules", ".bin", agent.BinaryName)
            : Path.Combine(versionDir, "bin", agent.BinaryName);

    /// <summary>The file ILD's own release install records its version and manifest address in.</summary>
    public static string ReleaseRecordIn(string versionDir) => Path.Combine(versionDir, "release.json");

    /// <summary>
    /// The version the install at <paramref name="versionDir"/> says it is, read from the package's own manifest (or a
    /// release install's record), so it needs no process; null when it does not say. Throws when that cannot be read.
    /// </summary>
    public static string? VersionRecordedIn(string versionDir, ManagedAgent agent)
    {
        var manifest = agent.NpmPackage is { } package
            ? Path.Combine(versionDir, "node_modules", package, "package.json")
            : ReleaseRecordIn(versionDir);
        return ReadIfThere(manifest) is { } json ? Text(json, "version") : null;
    }

    /// <summary>The file's text, or null only when there is no such file: one that cannot be read throws.</summary>
    internal static string? ReadIfThere(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// Replaces <paramref name="path"/> through a temp file and a single rename, so a reader
    /// never sees a half-written file.
    /// </summary>
    internal static void WriteFileAtomically(string path, string contents)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = Path.Combine(Path.GetDirectoryName(path)!, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(tmp, contents);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>The string property <paramref name="name"/> of a JSON object, or null when there is none or it is not JSON.</summary>
    internal static string? Text(string json, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The active version id named by the pointer file, or null when no pointer
    /// exists or it is empty/unreadable. This is what the pointer says is active,
    /// independent of whether that version's binary is still on disk.
    /// </summary>
    public static string? CurrentVersionId(string dataRoot, ManagedAgent agent)
    {
        var pointer = PointerFile(dataRoot, agent);
        if (!File.Exists(pointer)) return null;

        try
        {
            var versionId = File.ReadAllText(pointer).Trim();
            return string.IsNullOrWhiteSpace(versionId) ? null : versionId;
        }
        catch { return null; }
    }

    /// <summary>
    /// The launch path of the active <c>/data</c> install, or null when no
    /// install is present or the pointer names a version whose binary is gone.
    /// </summary>
    public static string? CurrentBinaryPath(string dataRoot, ManagedAgent agent)
    {
        if (CurrentVersionId(dataRoot, agent) is not { } versionId) return null;

        var binary = BinaryIn(VersionDir(dataRoot, agent, versionId), agent);
        return File.Exists(binary) ? binary : null;
    }

    /// <summary>
    /// Resolve the data root the same way the host does (see Program.cs): the
    /// <c>ILD_DATA_PATH</c> env var wins, otherwise the literal <c>data</c>.
    /// Adapters read it directly here so launch-path resolution stays free of
    /// DI plumbing.
    /// </summary>
    /// <param name="environment">Where <c>ILD_DATA_PATH</c> is read; the process environment by default.</param>
    public static string ResolveDataRoot(IProcessEnvironment? environment = null)
        => (environment ?? ProcessEnvironment.Current).Get("ILD_DATA_PATH") is { Length: > 0 } p ? p : "data";

    /// <summary>
    /// The command an adapter should launch for <paramref name="agent"/>:
    /// the active <c>/data</c> install when present, otherwise the bare command
    /// name on <c>PATH</c> (which resolves only if the agent was installed
    /// separately, since it is no longer baked into the image). An explicit
    /// <c>binaryPath</c> in the provider config still overrides this (it is
    /// consulted first by the caller).
    /// </summary>
    /// <param name="environment">Where the data root is configured (see <see cref="ResolveDataRoot"/>).</param>
    public static string ResolveCommand(ManagedAgent agent, IProcessEnvironment environment)
        => ResolveCommand(agent, ResolveDataRoot(environment));

    /// <inheritdoc cref="ResolveCommand(ManagedAgent, IProcessEnvironment)"/>
    public static string ResolveCommand(ManagedAgent agent, string dataRoot)
        => CurrentBinaryPath(dataRoot, agent) ?? agent.Command;
}
