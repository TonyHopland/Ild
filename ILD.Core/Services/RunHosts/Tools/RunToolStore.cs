using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ILD.Core.Services.RunHosts.Tools;

/// <summary>What a run's commands get from the store: the directories to put first on <c>PATH</c>, the ones to put
/// last (<see cref="Fallback"/>), and the variables a toolchain needs (<c>DOTNET_ROOT</c>, <c>JAVA_HOME</c>).</summary>
public sealed record RunToolEnvironment(
    IReadOnlyList<string> Path, IReadOnlyDictionary<string, string> Variables, IReadOnlyList<string> Installed, IReadOnlyList<string>? Fallback = null,
    IReadOnlyList<RunToolMount>? Mounts = null, IReadOnlyList<string>? Added = null)
{
    public static readonly RunToolEnvironment None = new([], new Dictionary<string, string>(), []);

    /// <summary>The zones of the store the run mounts, read-only: only those it has something in.</summary>
    public IReadOnlyList<RunToolMount> Zones => Mounts ?? [];

    /// <summary>
    /// What one run gets from the store's zones: the repository's tools after the core toolchains, both before the agents,
    /// and the agents' Node last. A variable the first zone names is kept, and a zone's wins over a listed tool's.
    /// </summary>
    public static RunToolEnvironment Merge(RunToolEnvironment? agents, RunToolEnvironment? toolchains, RunToolEnvironment? repository, IReadOnlyList<RunUserTool>? userTools = null)
    {
        RunToolEnvironment[] parts = [.. new[] { toolchains, repository, agents }.OfType<RunToolEnvironment>()];
        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in parts)
            foreach (var (name, value) in part.Variables)
                variables.TryAdd(name, value);
        var listed = userTools ?? [];
        foreach (var (name, value) in listed.SelectMany(t => t.Variables))
            variables.TryAdd(name, value);
        var first = parts.SelectMany(p => p.Path).Distinct(StringComparer.Ordinal).ToList();
        return new RunToolEnvironment(
            first,
            variables,
            [.. parts.SelectMany(p => p.Installed), .. listed.Select(t => $"{t.Name}@{t.Version}")],
            [.. parts.SelectMany(p => p.Fallback ?? []).Except(first, StringComparer.Ordinal).Distinct(StringComparer.Ordinal)],
            [.. parts.SelectMany(p => p.Zones), .. listed.Select(t => t.Mount)],
            [.. listed.SelectMany(t => t.Path).Distinct(StringComparer.Ordinal)]);
    }

    /// <summary>The variables a toolchain installer needs to find the tools already installed: their <c>PATH</c> ahead of the image's, and what they set.</summary>
    public IReadOnlyList<string> ForInstaller()
        =>
        [
            $"PATH={string.Join(':', Path.Append(ImagePath).Distinct(StringComparer.Ordinal))}",
            .. Variables.OrderBy(v => v.Key, StringComparer.Ordinal).Select(v => $"{v.Key}={v.Value}"),
        ];

    /// <summary>The image's own <c>PATH</c>, after everything the store and the run's home add.</summary>
    public const string ImagePath = "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";

    /// <summary>
    /// The environment every command in the run starts with: the toolchains first on <c>PATH</c>, then the agents, then
    /// <c>$HOME/.local/bin</c>, where <c>npm install -g</c> puts what the agent installs (the store is read-only), then
    /// the tools listed in Settings (<see cref="Added"/>), then
    /// the <see cref="Fallback"/>: the agents' own Node, so <c>npx</c> starts the MCP servers a provider names in every
    /// run, while a project's own Node comes first. Then the image's own.
    /// </summary>
    public IReadOnlyList<string> For(string home)
    {
        var local = $"{home}/.local";
        var path = string.Join(':', Path.Append($"{local}/bin").Concat(Added ?? []).Concat(Fallback ?? []).Append(ImagePath).Distinct(StringComparer.Ordinal));
        return
        [
            $"PATH={path}",
            $"NPM_CONFIG_PREFIX={local}",
            .. Variables.OrderBy(v => v.Key, StringComparer.Ordinal).Select(v => $"{v.Key}={v.Value}"),
        ];
    }
}

/// <summary>The zones of the store (docs/adr/0035-run-toolchains.md): each is written by an installer that mounts only it.</summary>
public enum RunToolZone
{
    /// <summary>The agents' Node and the agent CLIs: ILD's own picks.</summary>
    Agents,

    /// <summary>The mise core tools, shared by every repository.</summary>
    Toolchains,

    /// <summary>Everything else a repository names: one folder of the repository's own for each set of specs.</summary>
    Repository,

    /// <summary>Every repository's zone at once, mounted only by the installer that removes the zones of repositories ILD no longer has.</summary>
    Repositories,

    /// <summary>One installed version of a tool listed in Settings.</summary>
    UserTool,

    /// <summary>Every <see cref="UserTool"/> zone at once, as <see cref="Repositories"/> is for the repositories'.</summary>
    UserTools,
}

/// <summary>
/// A zone as a run or installer mounts it: <see cref="Id"/> says which repository's for <see cref="RunToolZone.Repository"/> and
/// which installed version for <see cref="RunToolZone.UserTool"/>, whose <see cref="Name"/> is the tool's.
/// </summary>
public sealed record RunToolMount(RunToolZone Zone, Guid Id = default, string? Name = null)
{
    /// <summary>Where the zone is mounted. A repository's zone is always at the same path, since a container mounts only one, and a listed tool's at its name's, whatever the version.</summary>
    public string MountPath => Zone switch
    {
        RunToolZone.Agents => RunToolStore.Root,
        RunToolZone.Toolchains => RunToolStore.ToolchainsRoot,
        RunToolZone.UserTool => $"{RunToolStore.UserToolsRoot}/{Name ?? "orphan"}",
        RunToolZone.UserTools => RunToolStore.UserToolsRoot,
        _ => RunToolStore.RepositoryToolsRoot,
    };

    /// <summary>The name of the volume holding the zone on a container engine, from the store's base name. The agents' is never the base name itself: that volume held everything before the zones, and what a repository's install script could write there is not reused.</summary>
    public string VolumeName(string agentsVolume) => Zone switch
    {
        RunToolZone.Agents => $"{agentsVolume}-agents",
        RunToolZone.Toolchains => $"{agentsVolume}-toolchains",
        RunToolZone.Repositories or RunToolZone.UserTools => throw new InvalidOperationException($"the {Zone} zones are folders of one claim; there is no volume for them"),
        RunToolZone.UserTool => $"{agentsVolume}-user-{Id:N}",
        _ => $"{agentsVolume}-repo-{Id:N}",
    };

    /// <summary>The folder of the store's claim the zone is on Kubernetes, mounted as a <c>subPath</c>.</summary>
    public string SubPath => Zone switch
    {
        RunToolZone.Agents => "ild",
        RunToolZone.Toolchains => "toolchains",
        RunToolZone.Repositories => "repo-tools",
        RunToolZone.UserTool => $"user-tools/{Id:N}",
        RunToolZone.UserTools => "user-tools",
        _ => $"repo-tools/{Id:N}",
    };
}

/// <summary>
/// The shared, read-only store of toolchains and agent CLIs runs mount (docs/adr/0035-run-toolchains.md). ILD fills it
/// by running <see cref="InstallScript"/> as the runner's user in a short-lived installer that mounts it writable:
/// mise installs each toolchain once per version, npm each agent once per version, and each leaves a manifest a later
/// run reads instead of installing again. Runs never run mise; they get the <c>PATH</c> and variables the manifests name.
/// </summary>
public static class RunToolStore
{
    /// <summary>Where the agents' zone is mounted, in its installer and in every run.</summary>
    public const string Root = "/opt/ild-tools";

    /// <summary>Where the core toolchains' zone is mounted.</summary>
    public const string ToolchainsRoot = "/opt/ild-toolchains";

    /// <summary>Where the zone of the run's repository is mounted; its folders are <see cref="RepositoryFolder"/>.</summary>
    public const string RepositoryToolsRoot = "/opt/ild-repo-tools";

    /// <summary>Under which each tool listed in Settings is mounted, in a folder of its name.</summary>
    public const string UserToolsRoot = "/opt/ild-user-tools";

    /// <summary>What an installer of a listed tool exits with when nothing newer than the installed version is there.</summary>
    public const int NothingNewer = 200;

    /// <summary>What the check of a listed tool's zone exits with when the zone no longer holds it.</summary>
    public const int ZoneEmpty = 3;

    /// <summary>The install script, told a listed tool's own script.</summary>
    public static string UserToolScript(string? script) => Assigned("ILD_TOOL_SCRIPT", (script ?? "").Replace("\r\n", "\n", StringComparison.Ordinal)) + InstallScript;

    /// <summary>The path, variables and version the installer of a listed tool printed, only paths under <paramref name="root"/>; null when it printed none.</summary>
    public static (string Version, IReadOnlyList<string> Path, IReadOnlyDictionary<string, string> Variables)? ParseUserTool(string output, string root)
    {
        if (JsonLines(output).LastOrDefault(i => i["kind"]?.GetValue<string>() == "userTool") is not { } item) return null;
        var path = (item["path"] as JsonArray ?? []).Select(e => e?.GetValue<string>()).OfType<string>()
            .Where(p => p == root || p.StartsWith(root + "/", StringComparison.Ordinal)).ToList();
        var variables = (item["env"] as JsonObject ?? []).Where(v => v.Value is JsonValue).ToDictionary(v => v.Key, v => v.Value!.ToString(), StringComparer.Ordinal);
        return (item["version"]?.GetValue<string>() ?? "", path, variables);
    }

    private static string Assigned(string name, string value) => $"{name}='{value.Replace("'", "'\\''", StringComparison.Ordinal)}'\n";

    /// <summary>
    /// The folder in a repository's zone for these specs: a short hash of the sorted specs, so when a repository changes
    /// what it names it gets a fresh folder, and what an earlier set installed is not what the new one runs. <paramref name="builtOn"/>
    /// are the core toolchains (<c>python@3.12.1</c>) the repository's tools are installed against: a pipx venv or a gem names its
    /// interpreter by its folder, so when a toolchain moves to a newer version the tools are installed again, in a folder of their own.
    /// </summary>
    public static string RepositoryFolder(IReadOnlyList<RunTool> tools, bool ignoreScripts, IEnumerable<string>? builtOn = null)
    {
        var specs = string.Join('\n', tools.Select(t => t.ToString()).Order(StringComparer.Ordinal)) + (ignoreScripts ? "\nignore-scripts" : "")
            + string.Concat((builtOn ?? []).Order(StringComparer.Ordinal).Select(b => "\nbuilt-on " + b));
        return $"{RepositoryToolsRoot}/{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(specs)))[..16]}";
    }

    /// <summary>The Node the agent CLIs run on, whatever the project's is.</summary>
    public static readonly RunTool AgentNode = new("node", RunToolDetector.DefaultNodeVersion);

    /// <summary>The install script's argument for <see cref="AgentNode"/>.</summary>
    public static string AgentNodeArgument => $"agentnode={AgentNode}";

    /// <summary>
    /// The installer's environment: mise's data in <paramref name="root"/>, its own state in the installer's scratch.
    /// Install scripts (npm's postinstall) are off unless <paramref name="ignoreScripts"/> is false, which only the
    /// agents' zone's own npm call and a repository that did not opt out in its own zone allow.
    /// </summary>
    public static IReadOnlyList<string> InstallerEnvironment(string root, bool ignoreScripts, TimeSpan? refresh = null, int minReleaseAgeDays = 0)
        =>
        [
            "HOME=/tmp",
            $"ILD_TOOLS_ROOT={root}",
            $"MISE_DATA_DIR={root}/mise",
            $"MISE_CACHE_DIR={root}/cache/mise",
            "MISE_STATE_DIR=/tmp/mise-state",
            "MISE_CONFIG_DIR=/tmp/mise-config",
            "MISE_YES=1",
            "MISE_DOTNET_ISOLATED=1",
            $"npm_config_cache={root}/cache/npm",
            .. ignoreScripts ? new[] { "npm_config_ignore_scripts=true" } : [],
            .. refresh is { } interval ? new[] { $"ILD_TOOLS_REFRESH_SECONDS={(long)interval.TotalSeconds}" } : [],
            .. minReleaseAgeDays > 0 ? new[] { $"ILD_TOOLS_MIN_RELEASE_AGE_DAYS={minReleaseAgeDays}" } : [],
        ];

    /// <summary>
    /// The store paths in the environment of a run, chat, sign-in or installer, given as <c>NAME=value</c> entries: each
    /// <c>PATH</c> entry and variable value that lies in a zone. What pruning must never remove.
    /// </summary>
    public static IReadOnlyList<string> ActivePaths(IEnumerable<string> environment)
    {
        string[] zones = [Root + "/", ToolchainsRoot + "/", RepositoryToolsRoot + "/"];
        return
        [
            .. environment
                .Select(e => e.IndexOf('=') is var eq and > 0 ? e[(eq + 1)..] : "")
                .SelectMany(value => value.Split(':'))
                .Where(path => zones.Any(zone => path.StartsWith(zone, StringComparison.Ordinal)))
                .Distinct(StringComparer.Ordinal),
        ];
    }

    /// <summary>
    /// The install script of a store, told what already has a size, which it then need not measure: the items' paths, and the
    /// store's folder for its caches.
    /// </summary>
    public static string StoreScript(IReadOnlyList<string> sized) => Assigned("ILD_TOOLS_SIZED", string.Join('\n', sized)) + InstallScript;

    /// <summary>The prune script: the install script, run with <c>prune</c>, told which paths are in use. Zone-only paths, one per line, in a single-quoted assignment.</summary>
    public static string PruneScript(IReadOnlyList<string> keep)
        => Assigned("ILD_KEEP", string.Join('\n', keep)) + InstallScript;

    /// <summary>What a prune of a zone is told: <paramref name="mode"/> is empty for a store (the agents' or the toolchains' zone), <c>folders</c> for a repository's zone, <c>orphan</c> for a zone of its own this ILD no longer lists (a removed repository's, or a listed tool's install), <c>zones</c> for every such zone at once.</summary>
    public static IReadOnlyList<string> PruneArguments(string mode, int unusedDays, IEnumerable<Guid>? live = null, IEnumerable<Guid>? gone = null)
        =>
        [
            "prune",
            $"unused-days={unusedDays}",
            .. mode.Length == 0 ? [] : new[] { mode },
            .. (live ?? []).Select(id => $"live={id:N}"),
            .. (gone ?? []).Select(id => $"gone={id:N}"),
        ];

    /// <summary>The script's arguments that keep the given agent versions from being pruned as unused.</summary>
    public static IReadOnlyList<string> KeptArguments(IReadOnlyList<(string Key, string Version)> agents)
        => [.. agents.Select(a => $"used={a.Key}|{a.Version}")];

    /// <summary>Whether <paramref name="argument"/> is one of <see cref="KeptArguments"/>.</summary>
    public static bool IsKeptArgument(string argument) => argument.StartsWith("used=", StringComparison.Ordinal);

    /// <summary>What a prune said: what it removed, the repositories' zones it left (the <c>zones</c> mode), and what it noted about itself.</summary>
    public sealed record PruneOutput(IReadOnlyList<Pruned> Removed, IReadOnlyList<Guid> Present, IReadOnlyList<string> Notes, IReadOnlySet<Guid>? Listed = null);

    /// <summary>The repositories' zones a <c>zones</c> prune listed as remaining.</summary>
    public static IReadOnlyList<Guid> ParsePresent(string output)
        => [.. JsonLines(output).Where(i => i["kind"]?.GetValue<string>() == "present").Select(i => Guid.TryParseExact(i["id"]?.GetValue<string>(), "N", out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty)];

    /// <summary>What a prune removed (<c>kind</c> <c>removed</c>): the path and its size, when the script could tell; and whether it emptied a zone ILD can now delete.</summary>
    public sealed record Pruned(string Path, long Bytes, bool EmptiedZone);

    /// <summary>What an installer's output says it removed.</summary>
    public static IReadOnlyList<Pruned> ParsePruned(string output)
    {
        var removed = new List<Pruned>();
        foreach (var item in JsonLines(output))
        {
            if (item["kind"]?.GetValue<string>() is not ("removed" or "zone") || item["path"]?.GetValue<string>() is not { } path) continue;
            removed.Add(new Pruned(path, item["bytes"]?.GetValue<long>() ?? 0, item["kind"]!.GetValue<string>() == "zone"));
        }
        return removed;
    }

    // The lines of an installer's output that are JSON objects.
    private static IEnumerable<JsonNode> JsonLines(string output)
    {
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            JsonNode? item;
            try { item = JsonNode.Parse(line); }
            catch (JsonException) { continue; }
            if (item is not null) yield return item;
        }
    }

    /// <summary>One store or listed tool's zone as the script lists it, at the folder <see cref="Dir"/>.</summary>
    public sealed record Listed(string Dir, IReadOnlyList<HeldItem> Items, long? OtherBytes, bool Cut = false);

    // A repository writes its own zone, so what is listed of it is bounded.
    private const int MaxListedStores = 200, MaxListedItems = 500, MaxListedText = 100, MaxListedPath = 400;

    /// <summary>
    /// What an installer's output says the store holds. <c>Complete</c> says the list was not cut short, by the script or
    /// by these bounds; a store that something was left out of is <see cref="Listed.Cut"/>.
    /// </summary>
    public static (IReadOnlyList<Listed> Stores, bool Complete) ParseHeld(string output)
    {
        var stores = new List<Listed>();
        var complete = false;
        var cut = false;
        foreach (var line in JsonLines(output))
        {
            var kind = Text(line["kind"], 20);
            if (kind == "held-end") complete = true;
            if (kind != "held" || Text(line["dir"], MaxListedPath) is not { Length: > 0 } dir) continue;
            if (stores.Count == MaxListedStores)
            {
                cut = true;
                stores[^1] = stores[^1] with { Cut = true };
                continue;
            }
            var listed = (line["items"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            var tooMany = listed.Count > MaxListedItems;
            cut |= tooMany;
            var items = listed.Take(MaxListedItems).Select(i => new HeldItem(
                Text(i["type"], 20), Text(i["name"], MaxListedText), Text(i["version"], MaxListedText), Text(i["path"], MaxListedPath),
                Number(i["asked"]) is { } asked and > 0 and < 100_000_000_000 ? DateTimeOffset.FromUnixTimeSeconds(asked) : null,
                i["named"] is JsonValue named && named.TryGetValue<bool>(out var yes) && yes,
                Number(i["bytes"]))).ToList();
            stores.Add(new Listed(dir, items, Number(line["other"]), tooMany));
        }
        return (stores, complete && !cut);

        static string Text(JsonNode? node, int max)
            => node is JsonValue value && value.TryGetValue<string>(out var text) ? text.Length <= max ? text : text[..max] : "";
        static long? Number(JsonNode? node) => node is JsonValue value && value.TryGetValue<long>(out var number) && number >= 0 ? number : null;
    }

    /// <summary>Whether a .NET SDK came out of an installer still waiting for its credential provider, which a later one tries again.</summary>
    public static bool LacksCredentialProvider(string output)
        => JsonLines(output).Any(i => i["kind"]?.GetValue<string>() == "tool"
            && i["spec"]?.GetValue<string>().Split('@')[0] == "dotnet"
            && i["nuget"]?.GetValue<bool>() != true);

    /// <summary>The toolchains an installer moved to a newer version: <c>spec</c>, <c>from</c>, <c>to</c>.</summary>
    public static IReadOnlyList<(string Spec, string From, string To)> ParseRefreshed(string output)
    {
        return [.. JsonLines(output).Where(i => i["kind"]?.GetValue<string>() == "refreshed")
            .Select(i => (i["spec"]?.GetValue<string>() ?? "?", i["from"]?.GetValue<string>() ?? "?", i["to"]?.GetValue<string>() ?? "?"))];
    }

    /// <summary>The script's arguments: the agents' Node first, then each toolchain, then each agent.</summary>
    public static IReadOnlyList<string> Arguments(IReadOnlyList<RunTool> tools, IReadOnlyList<RunAgent> agents)
    {
        var arguments = new List<string>();
        if (agents.Any(a => a.ReleaseManifest is null)) arguments.Add(AgentNodeArgument);
        arguments.AddRange(tools.Select(t => $"tool={t}"));
        arguments.AddRange(agents.Select(a => a.ReleaseManifest is { } manifest
            ? "release=" + JsonSerializer.Serialize(new { key = a.Agent.Key, manifest, version = a.Version, bin = a.Agent.BinaryName, entry = a.Agent.Release!.ArchiveEntry })
            : $"agent={a.Agent.Key}|{a.Agent.NpmPackage}|{a.Version}|{a.Agent.BinaryName}"));
        return arguments;
    }

    /// <summary>
    /// Installs what its arguments name, each only when the store lacks it, and prints one JSON line per toolchain and
    /// agent: <c>{"kind":"tool","spec","version","path":[…],"env":{…}}</c>, <c>{"kind":"agent","key","version","path":[…]}</c>.
    /// Installs log to stderr. A lock file per item lets runs, and ILDs, that share the store install at the same time. A loose
    /// spec is looked at again once per ILD_TOOLS_REFRESH_SECONDS and a newer version installed beside the old one (and then a
    /// <c>{"kind":"refreshed",…}</c> line is printed). With the first argument <c>prune</c> it removes what nothing needs instead
    /// (see <see cref="PruneArguments"/>): <c>{"kind":"removed","path","bytes"}</c> per thing, <c>{"kind":"zone","path","bytes"}</c> for a repository's zone it
    /// emptied, and <c>{"kind":"present","id"}</c> for each repository zone the <c>zones</c> mode left.
    /// </summary>
    public const string InstallScript = """
        set -euo pipefail
        # A failure inside $(…) stops the script too.
        shopt -s inherit_errexit
        # The store's root; another only in tests.
        root="${ILD_TOOLS_ROOT:-/opt/ild-tools}"
        base_path="$PATH"

        # What this run installed, which an install measures, as it does what has no saved size: the manifests and agent folders.
        fresh=()

        manifest_for() { printf '%s/manifests/%s.json' "$root" "$(printf '%s' "$1" | tr -c 'A-Za-z0-9._@-' '_')"; }

        # Runs a command with the PATH and variables a manifest names, as a run would.
        in_tool_env() {
          local m="$1" kv; shift
          (
            while IFS= read -r kv; do export "$kv"; done < <(jq -r '.env | to_entries[] | "\(.key)=\(.value)"' "$m")
            PATH="$(jq -r '.path | join(":")' "$m"):$base_path" "$@"
          )
        }

        # The Azure Artifacts credential provider. It turns the VSS_NUGET_EXTERNAL_FEED_ENDPOINTS ILD hands a run into
        # credentials for its private NuGet feeds; without it a restore from one fails with a 401. The package is Microsoft's,
        # under terms that do not let ILD ship it, so it is downloaded from nuget.org at the version and SHA-256 pinned here
        # (one package serves every architecture; to bump, change both). A runner image of one's own may carry it in the
        # folder below, whose version then wins; the folder is another only in tests.
        credprovider_feed="${ILD_CREDPROVIDER_FEED:-/usr/local/share/ild/nuget-credprovider}"
        credprovider_package=microsoft.artifacts.credentialprovider.nuget.tool
        credprovider_pin=2.0.5
        credprovider_sha256=bcaf73a243dd61d1bc7d07bc2e70f297e024cfec6ccd92fb8ae138d399d31e07

        # The version of the credential provider this image carries, printed; nothing when it has no package. An image
        # with more than one is not guessed at: which one it means is for whoever built it to say.
        image_credprovider_version() {
          local packages=("$credprovider_feed/$credprovider_package".*.nupkg) version
          [ -e "${packages[0]}" ] || return 0
          if [ "${#packages[@]}" -gt 1 ]; then
            echo "the Azure Artifacts credential provider is ambiguous: $credprovider_feed has more than one $credprovider_package package (${packages[*]##*/}); leave one" >&2
            return 1
          fi
          version="${packages[0]##*/"$credprovider_package".}"
          printf '%s\n' "${version%.nupkg}"
        }

        # Puts the package of the pinned version into the folder $1: from another SDK's completed install, which keeps it, or
        # else from nuget.org. Either is used only with the pinned checksum.
        fetch_credprovider() {
          local file="$credprovider_package.$credprovider_pin.nupkg" url kept
          url="https://api.nuget.org/v3-flatcontainer/$credprovider_package/$credprovider_pin/$file"
          for kept in "$root/nuget-credprovider/$credprovider_pin"/*/.store/"$credprovider_package/$credprovider_pin/$credprovider_package/$credprovider_pin/$file"; do
            if [ -e "${kept%%/.store/*}/.ild-complete" ] && cp "$kept" "$1/$file" \
              && printf '%s  %s\n' "$credprovider_sha256" "$1/$file" | sha256sum -c --status; then return 0; fi
          done
          curl -fsSL --connect-timeout 20 --max-time 300 -o "$1/$file" "$url" || { echo "could not download $url" >&2; return 1; }
          printf '%s  %s\n' "$credprovider_sha256" "$1/$file" | sha256sum -c --status \
            || { echo "what was downloaded from $url does not match the checksum ILD pins" >&2; return 1; }
        }

        # Installs the provider tool of version $2 for the SDK of manifest $1 into the folder $3, once.
        install_credprovider() {
          local m="$1" version="$2" dir="$3" source="$credprovider_feed"
          mkdir -p "${dir%/*}"
          exec 8>>"$dir.lock"; flock 8
          [ ! -e "$dir/.ild-complete" ] || return 0
          rm -rf "$dir"
          if [ -z "$(image_credprovider_version)" ]; then
            source="$(mktemp -d)"
            # Expanded now: the local is gone when the subshell exits.
            trap "rm -rf -- '$source'" EXIT
            fetch_credprovider "$source"
          fi
          in_tool_env "$m" env DOTNET_CLI_HOME=/tmp/ild-credprovider NUGET_PACKAGES=/tmp/ild-credprovider/packages \
            DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 \
            dotnet tool install Microsoft.Artifacts.CredentialProvider.NuGet.Tool \
            --version "$version" --source "$source" --tool-path "$dir"
          [ -x "$dir/nuget-plugin-microsoft-artifacts-credential-provider" ] || { echo "the package installed no provider command" >&2; return 1; }
          touch "$dir/.ild-complete"
        }

        # The version of the provider a toolchain is to have: the image package's, else the pinned one.
        wanted_credprovider_version() {
          local image
          image="$(image_credprovider_version)" || return 1
          printf '%s\n' "${image:-$credprovider_pin}"
        }

        # Gives a .NET toolchain the credential provider, on its PATH, where NuGet looks for nuget-plugin-* commands
        # from SDK 9.0.200 on. An older SDK does not look there, so it gets none. Installed once per SDK version, and again
        # when the wanted version is another than the one the manifest records. A provider that cannot be had never fails
        # the toolchain: the manifest is left as it is, so a later installer tries again.
        add_nuget_provider() {
          local m="$1" sdk dir credprovider_version log status
          credprovider_version="$(wanted_credprovider_version)"
          sdk="$(in_tool_env "$m" dotnet --version)"
          if ! printf '%s\n' "$sdk" | awk -F. '{ exit !($1 > 9 || ($1 == 9 && ($2 > 0 || $3 + 0 >= 200))) }'; then
            echo "dotnet SDK $sdk: no Azure Artifacts credential provider, which NuGet finds on PATH only from SDK 9.0.200 on" >&2
            jq -c --arg v "$credprovider_version" '.nuget = true | .credprovider = $v' "$m" > "$m.nuget"
            mv -f "$m.nuget" "$m"
            return 0
          fi
          dir="$root/nuget-credprovider/$credprovider_version/$sdk"
          log="$(mktemp)"
          # A subshell of its own, as in refresh_tool: its errexit must hold, and its failure must not end the script.
          set +e
          ( set -e; install_credprovider "$m" "$credprovider_version" "$dir" ) > "$log" 2>&1
          status=$?
          set -e
          cat "$log" >&2
          if [ "$status" -ne 0 ]; then
            local outcome="has no Azure Artifacts credential provider, so a restore from a private feed fails with 401"
            if [ "$(jq -r '.nuget // false' "$m")" = true ]; then
              outcome="keeps the Azure Artifacts credential provider it has, as version $credprovider_version could not be installed"
            fi
            # ILD logs the lines that start "ild: " also when the installer succeeds.
            echo "ild: the .NET SDK $sdk $outcome ($(tail -n 2 "$log" | paste -sd ';' -)); a later install tries again; a whitelist has to allow api.nuget.org in the Installers scope of Settings → Network" >&2
            rm -f "$log"
            return 0
          fi
          rm -f "$log"
          jq -c --arg dir "$dir" --arg v "$credprovider_version" --arg zone "$root/nuget-credprovider/" \
            '.path = ((.path // []) | map(select(startswith($zone) | not))) + [$dir] | .nuget = true | .credprovider = $v' "$m" > "$m.nuget"
          mv -f "$m.nuget" "$m"
        }

        # A .NET manifest without the credential provider (no "nuget" field), or one whose provider is not the wanted one
        # (no recorded version counts as another), gets it. An image whose package is ambiguous leaves the manifest as it is
        # for add_nuget_provider to say so.
        needs_nuget() {
          [ "${1%%@*}" = dotnet ] || return 1
          [ "$(jq -r '.nuget // false' "$2")" != true ] && return 0
          local wanted
          wanted="$(wanted_credprovider_version 2>/dev/null)" || return 0
          [ "$wanted" != "$(jq -r '.credprovider // ""' "$2")" ]
        }

        # Records that something asked for an item now; pruning removes what has not been asked for in a long while.
        stamp_for() { printf '%s/used/%s' "$root" "$(printf '%s' "$1" | tr -c 'A-Za-z0-9._@-' '_')"; }
        touch_used() { mkdir -p "$root/used"; touch "$(stamp_for "$1")"; }

        # A spec that names an exact version (10.0.100) is the repository's own choice and is never moved.
        is_exact() { [[ "${1##*@}" =~ ^[0-9]+\.[0-9]+\.[0-9]+([.+-].*)?$ ]]; }

        # $1 when it is a whole number, else nothing. Bash runs commands written in what it evaluates as arithmetic, so what a
        # repository can write (a folder's name, a file's content) passes through this before any sum.
        whole_number() { if [[ "$1" =~ ^(0|[1-9][0-9]*)$ ]]; then printf '%s' "$1"; fi; }

        # Whether a loose spec is due to be asked what it resolves to now: the interval has passed since its manifest was made
        # or last checked. Without ILD_TOOLS_REFRESH_SECONDS nothing is refreshed.
        refresh_due() {
          [ -n "${ILD_TOOLS_REFRESH_SECONDS:-}" ] || return 1
          is_exact "$1" && return 1
          local resolved
          resolved="$(whole_number "$(jq -r '.resolved_at // 0' "$2")")"
          [ $(( $(date +%s) - ${resolved:-0} )) -ge "$ILD_TOOLS_REFRESH_SECONDS" ]
        }

        # Touches the version folders a manifest names, so pruning leaves them for a while after the manifest moves on: a run
        # that was handed their paths a moment ago has not started yet.
        mark_superseded() {
          local dir
          while IFS= read -r dir; do [ -d "$dir" ] && touch "$dir"; done < <(jq -r --arg mise "$root/mise/installs/" --arg cred "$root/nuget-credprovider/" '
            [(.path // [])[], ((.env // {}) | to_entries[] | .value)] | map(select(type == "string")) | .[]
            | if startswith($mise) then $mise + (.[($mise | length):] | split("/") | .[0:2] | join("/"))
              elif startswith($cred) then $cred + (.[($cred | length):] | split("/") | .[0:2] | join("/"))
              else empty end' "$1" | sort -u)
          return 0
        }

        # Writes the manifest of an installed toolchain: where mise put it, and what its environment adds. The folder is the
        # real one, so a symlink for a loose version (installs/node/24) never moves a manifest to a newer install.
        write_manifest() {
          local install="$1" spec="$2" out="$3" where real envjson
          where="$(mise where "$install")" || return 1
          real="$(readlink -f "$where")" || return 1
          envjson="$(cd / && PATH="$base_path" mise env --json "$install")" || return 1
          jq -cn --arg spec "$spec" --arg where "$where" --arg real "$real" --arg base "$base_path" --argjson env "$envjson" --argjson at "$(date +%s)" '
            def real: if type == "string" and (startswith($where + "/") or . == $where) then $real + .[($where | length):] else . end;
            ((($env.PATH // "") | split(":")) - ($base | split(":")) | map(select(length > 0))) as $added
            | {spec: $spec, version: ($real | split("/") | last), resolved_at: $at,
               path: (if ($added | length) > 0 then ($added | map(real)) else [$real + "/bin"] end),
               env: ($env | del(.PATH) | with_entries(select(.key | test("^_?_?MISE") | not)) | map_values(real))}' > "$out" || return 1
          [ -s "$out" ]
        }

        # Whether a version was published, by the date mise lists for it, at least $3 days ago. One with no date is not.
        old_enough() {
          local listed
          # mise lists nothing for <tool>@latest, so that spec is listed by the tool's name.
          listed="$(timeout 60 mise ls-remote --json "${1%@latest}")" || return 1
          # A date may carry Z, a numeric offset, or no zone at all (Java's): that one is UTC.
          printf '%s' "$listed" | jq -e --arg v "$2" --argjson days "$3" --argjson now "$(date +%s)" '
            def epoch:
              sub("\\.[0-9]+"; "") | if test("^[0-9]{4}-[0-9]{2}-[0-9]{2}$") then . + "T00:00:00Z" else . end
              | (capture("^(?<t>.*?)(?<o>Z|[+-][0-9]{2}:?[0-9]{2})$") // {t: ., o: "Z"}) as $p
              | ($p.t + "Z" | fromdateiso8601)
                - (if $p.o == "Z" then 0 else (($p.o[0:1] | if . == "-" then -1 else 1 end) * (($p.o[1:3] | tonumber) * 3600 + ($p.o[-2:] | tonumber) * 60)) end);
            [.[] | select(.version == $v and (.created_at | type) == "string") | (.created_at | epoch)]
            | length > 0 and (.[0] <= $now - $days * 86400)' > /dev/null 2>&1
        }

        # Prints the version a loose spec resolves to now when that is newer than $2 and may be adopted; nothing otherwise.
        # Fails, with a warning, where it could not be told.
        newer_version() {
          local spec="$1" current="$2" latest
          # A Rust channel (stable, beta, nightly) answers its own name, not a version, so there is nothing to compare: it keeps its
          # first install, and a rust-toolchain file naming a version is how one moves.
          case "${spec##*@}" in stable|beta|nightly) return 0 ;; esac
          # Only a version published at least ILD_TOOLS_MIN_RELEASE_AGE_DAYS ago is adopted: mise leaves out the younger ones, and one whose
          # release date it cannot tell is not adopted: mise lets such a version through, so the date of the one it answers is read from its list.
          # With none old enough (nothing printed) the version stays, quietly.
          local age=(); local days="${ILD_TOOLS_MIN_RELEASE_AGE_DAYS:-0}"
          [[ "$days" =~ ^[0-9]+$ ]] || days=0
          if [ "$days" -gt 0 ]; then age=(--minimum-release-age "${days}d"); fi
          if ! latest="$(timeout 60 mise latest "${age[@]}" "$spec")"; then
            echo "ild: could not check what $spec resolves to now; keeping $current" >&2
            return 1
          elif [ -z "$latest" ] && [ "$days" -gt 0 ]; then
            :
          elif [[ ! "$latest" =~ ^[0-9A-Za-z][0-9A-Za-z._+-]*$ ]]; then
            echo "ild: could not check what $spec resolves to now; keeping $current" >&2
            return 1
          elif [ "$latest" != "$current" ] && [ "$(printf '%s\n%s\n' "$current" "$latest" | sort -V | tail -n 1)" = "$latest" ]; then
            if [ "$days" -gt 0 ] && ! old_enough "$spec" "$latest" "$days"; then
              echo "ild: $latest of $spec has no release date ILD can read, or is younger than $days days; keeping $current" >&2
            else
              printf '%s\n' "$latest"
            fi
          fi
          return 0
        }

        # Asks what a loose spec resolves to now. When that is newer than the manifest's version it is installed beside the
        # old one and the manifest moves to it; runs that hold the old version keep its folder. A check that cannot be made, or
        # an install that fails, leaves the manifest at the version it has, with a warning: it is never a reason to fail a run.
        # The check is stamped either way, so a registry that is down is asked once per interval, not by every run.
        refresh_tool() {
          local spec="$1" m="$2" current latest installed
          current="$(jq -r '.version' "$m")"
          latest="$(newer_version "$spec" "$current")" || latest=""
          if [ -n "$latest" ]; then
            # A subshell of its own: errexit is off inside anything an `if` tests, and a half-made install must not pass for one.
            set +e
            ( set -e
              mise install "${spec%@*}@$latest"
              write_manifest "${spec%@*}@$latest" "$spec" "$m.tmp"
              if [ "${spec%@*}" = dotnet ]; then add_nuget_provider "$m.tmp"; fi ) >&2
            installed=$?
            set -e
            if [ "$installed" -eq 0 ]; then
              mark_superseded "$m"
              jq -cn --arg spec "$spec" --arg from "$current" --arg to "$(jq -r '.version' "$m.tmp")" '{kind: "refreshed", spec: $spec, from: $from, to: $to}'
              mv -f "$m.tmp" "$m"
              fresh+=("$m")
              return 0
            fi
            rm -f "$m.tmp"
            echo "ild: could not install $latest for $spec; keeping $current" >&2
          fi
          jq -c --argjson at "$(date +%s)" '.resolved_at = $at' "$m" > "$m.tmp" && mv -f "$m.tmp" "$m"
        }

        # Installs a toolchain once and leaves its manifest at manifest_for; a loose spec is looked at again once per interval.
        # Called as a command, never inside $(…): a failure there would not stop the script, and the run would start without
        # the toolchain it asked for.
        ensure_tool() {
          local spec="$1" m
          m="$(manifest_for "$spec")"
          touch_used "tool-$(basename "$m" .json)"
          if [ ! -s "$m" ] || needs_nuget "$spec" "$m" || refresh_due "$spec" "$m"; then
            exec 9>>"$m.lock"; flock 9
            if [ ! -s "$m" ]; then
              mise install "$spec" >&2
              write_manifest "$spec" "$spec" "$m.tmp"
              if [ "${spec%@*}" = dotnet ]; then add_nuget_provider "$m.tmp"; fi
              mv -f "$m.tmp" "$m"
              fresh+=("$m")
            else
              if refresh_due "$spec" "$m"; then refresh_tool "$spec" "$m"; fi
              if needs_nuget "$spec" "$m"; then
                cp "$m" "$m.tmp"
                add_nuget_provider "$m.tmp"
                mark_superseded "$m"
                mv -f "$m.tmp" "$m"
              fi
            fi
            exec 9>&-
          fi
          touch_used "tool-$(basename "$m" .json)"
        }

        # Writes the wrapper that starts an installed npm agent: on the agents' Node when the agent is a node script. It names that Node by its
        # folder, so it is written again whenever the agents' Node has moved on, and the Node it named before can then be pruned.
        wrap_agent() {
          local dir="$1" bin="$2" target tmp
          tmp="$dir/wrap/$bin.new.$$"
          target="$(readlink -f "$dir/node_modules/.bin/$bin")"
          if head -n1 "$target" | grep -q '^#!.*node'; then
            printf '#!/bin/sh\nexec "%s/node" "%s" "$@"\n' "$agent_node" "$target" > "$tmp"
          else
            printf '#!/bin/sh\nexec "%s" "$@"\n' "$target" > "$tmp"
          fi
          chmod 0755 "$tmp"
          if cmp -s "$tmp" "$dir/wrap/$bin"; then rm -f "$tmp"; else mv -f "$tmp" "$dir/wrap/$bin"; fi
        }

        # Starts an agent just installed, or one an update or rollback is about to select (ILD_AGENT_INSTALL): it has to answer
        # --version with a version. The first call that fails says why.
        check_agent() {
          local wrap="$1" out status=0
          out="$(cd /tmp && timeout -k 5 60 "$wrap" --version 2>&1 9>&-)" || status=$?
          if [ "$status" -eq 0 ] && [[ "$out" =~ [0-9]+\.[0-9]+\.[0-9]+ ]]; then return 0; fi
          echo "ild: '${wrap##*/} --version' does not start (exit $status): $(printf '%s' "$out" | tail -n 5)" >&2
          return 1
        }

        # Says that ILD keeps an agent's version (key|version): every folder of it here, a release's for each platform.
        keep_agent() {
          local key="${1%%|*}" version="${1#*|}" d
          for d in "$root/agents/$key/$version/" "$root/agents/$key/$version"-*/; do
            if [ -d "$d" ]; then d="${d%/}"; touch_used "agent-$key-${d##*/}"; fi
          done
        }

        # Installs an agent CLI once, at an exact version, with a wrapper that starts it on the agents' Node.
        ensure_agent() {
          local key="$1" package="$2" version="$3" bin="$4" dir
          dir="$root/agents/$key/$version"
          touch_used "agent-$key-$version"
          if [ ! -e "$dir/.ild-complete" ]; then
            mkdir -p "$root/agents/$key"
            exec 9>>"$root/agents/$key/$version.lock"; flock 9
            if [ ! -e "$dir/.ild-complete" ]; then
              rm -rf "$dir"; mkdir -p "$dir/wrap"
              # npm runs only the install scripts its package.json approves: the agent's own, nothing it depends on.
              printf '{"allowScripts":{"%s":true}}' "$package" > "$dir/package.json"
              (cd "$dir" && PATH="$agent_node:$base_path" npm install "$package@$version" --prefix "$dir" \
                --ignore-scripts=false --no-audit --no-fund --no-package-lock) >&2
              wrap_agent "$dir" "$bin"
              check_agent "$dir/wrap/$bin" || { rm -rf "$dir"; return 1; }
              touch "$dir/.ild-complete"
              fresh+=("$dir")
            fi
            exec 9>&-
          else
            wrap_agent "$dir" "$bin"
            if [ -n "${ILD_AGENT_INSTALL:-}" ]; then check_agent "$dir/wrap/$bin"; fi
          fi
          touch_used "agent-$key-$version"
          jq -cn --arg key "$key" --arg version "$version" --arg wrap "$dir/wrap" '{kind: "agent", key: $key, version: $version, path: [$wrap]}'
        }

        # Installs an agent shipped as a release archive, for this machine's platform (architecture, and musl or glibc: the naming and
        # the musl test mirror ManagedAgentService.ReleasePlatform, which does the same on ILD's own machine). What is guaranteed is
        # narrower than for an npm agent. The version ILD holds is used when it is already installed here, or when the manifest still
        # names it. A manifest names only the newest build, so otherwise the run gets that one and stderr says so. With the manifest
        # unreachable, the newest install already here is used, with a warning; with none, the script stops. An install that is
        # already complete makes no request when it is the version ILD holds. The extraction mirrors ManagedAgentRelease.InstallReleaseAsync.
        ensure_release_agent() {
          local key="$1" manifest="$2" want="$3" bin="$4" entry="$5" tool os arch platform info problem version="" url="" sha512="" dir newest
          for tool in curl sha512sum tar; do
            command -v "$tool" >/dev/null || { echo "ild: $tool is needed to install $key and is not on this machine" >&2; return 1; }
          done
          case "$(uname -s)" in Linux) os=linux ;; Darwin) os=darwin ;; *) echo "ild: $key has no build for $(uname -s)" >&2; return 1 ;; esac
          case "$(uname -m)" in x86_64|amd64) arch=amd64 ;; aarch64|arm64) arch=arm64 ;; *) echo "ild: $key has no build for $(uname -m)" >&2; return 1 ;; esac
          platform="${os}_${arch}"
          if [ "$os" = linux ] && compgen -G '/lib/*musl*' >/dev/null; then platform="${platform}_musl"; fi

          if [ -e "$root/agents/$key/$want-$platform/.ild-complete" ]; then
            version="$want"
          else
            # A manifest that cannot be read, or that is not usable, is treated alike: the newest install on this host stands in for it.
            problem=""
            if info="$(curl -fsSL "${manifest//\{platform\}/$platform}")"; then
              version="$(jq -r '.version // empty' <<< "$info" 2>/dev/null || true)"; url="$(jq -r '.url // empty' <<< "$info" 2>/dev/null || true)"; sha512="$(jq -r '.sha512 // empty' <<< "$info" 2>/dev/null || true)"
              case "$url" in https://*) ;; *) url="" ;; esac
              # The version names a folder in the store, so it is only taken as a version number, never as a path.
              [[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+([-+][0-9A-Za-z.-]+)?$ ]] || version=""
              if [ -z "$version" ] || [ -z "$url" ] || [ -z "$sha512" ]; then problem="the $key release manifest for $platform is incomplete"; fi
            else
              problem="could not read the $key release manifest for $platform"
            fi
            # An update or rollback never settles for another install that happens to be here.
            if [ -n "$problem" ] && [ -n "${ILD_AGENT_INSTALL:-}" ]; then echo "ild: $problem" >&2; return 1; fi
            if [ "${ILD_AGENT_INSTALL:-}" = exact ] && [ -z "$problem" ] && [ "$version" != "$want" ]; then
              echo "ild: $key $want cannot be installed: the release server offers only $version" >&2; return 1
            fi
            if [ -n "$problem" ]; then
              newest="$({ compgen -G "$root/agents/$key/*-$platform/.ild-complete" || true; } | sed -E "s|.*/agents/$key/(.*)-$platform/.ild-complete|\1|" | sort -V | tail -n 1)"
              if [ -z "$newest" ]; then echo "ild: $problem, and no $key is installed here" >&2; return 1; fi
              echo "ild: $problem; the installed $key $newest is used" >&2
              version="$newest"
            elif [ "$version" != "$want" ]; then
              echo "ild: $key $want is no longer offered; the release server names $version, which is installed instead" >&2
            fi
          fi

          dir="$root/agents/$key/$version-$platform"
          touch_used "agent-$key-$version-$platform"
          if [ -e "$dir/.ild-complete" ]; then
            if [ -n "${ILD_AGENT_INSTALL:-}" ]; then check_agent "$dir/wrap/$bin" || return 1; fi
          else
            fresh+=("$dir")
            mkdir -p "$root/agents/$key"
            # The lock is held by the subshell alone, so it is let go however the install ends.
            (
              exec 9>>"$root/agents/$key/$version-$platform.lock"; flock 9
              [ -e "$dir/.ild-complete" ] && exit 0
              rm -rf "$dir"; mkdir -p "$dir/wrap" "$dir/release"
              curl -fsSL -o "$dir/release.tar.gz" "$url" >&2 || { echo "ild: could not download $key $version from $url" >&2; exit 1; }
              printf '%s  %s\n' "$sha512" "$dir/release.tar.gz" | sha512sum -c - >&2 || { echo "ild: the downloaded $key archive does not match its manifest's checksum" >&2; exit 1; }
              tar -xzf "$dir/release.tar.gz" -C "$dir/release" "$entry" >&2 || { echo "ild: could not unpack $entry from the $key archive" >&2; exit 1; }
              rm -f "$dir/release.tar.gz"
              if [ ! -f "$dir/release/$entry" ] || [ -L "$dir/release/$entry" ]; then echo "ild: the $key archive has no regular file $entry" >&2; exit 1; fi
              chmod 0755 "$dir/release/$entry"
              printf '#!/bin/sh\nexec "%s" "$@"\n' "$dir/release/$entry" > "$dir/wrap/$bin"
              chmod 0755 "$dir/wrap/$bin"
              check_agent "$dir/wrap/$bin" || { rm -rf "$dir"; exit 1; }
              touch "$dir/.ild-complete"
            ) || return 1
          fi
          jq -cn --arg key "$key" --arg version "$version" --arg wrap "$dir/wrap" '{kind: "agent", key: $key, version: $version, path: [$wrap]}'
        }

        # -- Pruning ---------------------------------------------------------------------------------------------------------
        # `prune` mode: removes what nothing needs any more from the store at $root, and prints one JSON line per thing it
        # removed: {"kind":"removed","path","bytes"}; a repository zone it emptied is {"kind":"zone"}, one `zones` left is {"kind":"present","id"}. Run as the runner's user in an installer that mounts only the zone it
        # prunes. ILD_KEEP names the paths active runs, chats and installers have in their environment: nothing under them goes.

        # Superseded folders are left this long after their manifest moved on: ILD remembers what an install gave for up to a day, and
        # a run started from that, by this ILD or another, names the old folder. An agent version nothing has asked for in this long
        # is likewise no longer the one ILD selected (every ILD asks daily); its selected and previous ones are stamped with keep_agent.
        supersede_grace=172800

        age_of() { echo $(( $(date +%s) - $(stat -c %Y -- "$1") )); }

        emit_removed() { jq -cn --arg path "$1" --argjson bytes "${2:-0}" '{kind: "removed", path: $path, bytes: $bytes}'; }

        # The bytes under $1, within $2 seconds when given; nothing when not measured. du prints the folder's name after the size,
        # and a name may hold line breaks, so only the first field of the first line is read.
        size_of() {
          local bytes=""
          read -r bytes _ < <(${2:+timeout "$2"} du -sb -- "$1" 2>/dev/null) || true
          whole_number "$bytes"
        }

        # A lock is a file a repository's own scripts can replace with a link into another zone, which a pruner mounting several would
        # follow. Locks are opened for append, which never truncates, and a link is removed first: it is never what is locked.
        # Anything that is not a plain file (a directory or a pipe would hang or fail the open) goes the same way.
        unlink_link() { if [ -L "$1" ] || { [ -e "$1" ] && [ ! -f "$1" ]; }; then rm -rf -- "$1"; fi; }

        # Moved aside, then deleted, as remove_whole does: a delete that fails partway leaves a hidden .trash-* name the next prune
        # clears, never a folder that still looks installed (an agent's .ild-complete, a version mise counts as installed).
        remove_path() {
          local d="$1" bytes trash
          bytes="$(size_of "$d")"
          trash="${d%/*}/.trash-$$-$(basename "$d")"
          mv -- "$d" "$trash"
          if [ ! -L "$trash" ]; then chmod -R u+w -- "$trash" 2>/dev/null || true; fi
          rm -rf -- "$trash" || echo "ild: $trash could not be deleted; it is cleared at the next pass" >&2
          emit_removed "$d" "${bytes:-0}"
        }

        # Whether a path, or something under it, is named by what $refs lists.
        referenced() { awk -v d="$1" '$0 == d || index($0, d "/") == 1 { found = 1; exit } END { exit !found }' "$refs"; }

        # The age, in seconds, of the newest thing a zone's folder has been asked for; of the folder itself when nothing was.
        idle_for() {
          local newest
          newest="$(find "$1" -maxdepth 4 -type f \( -path '*/used/*' -o -path "$1/.seen" \) -printf '%T@\n' 2>/dev/null | sort -n | tail -n 1 || true)"
          if [ -z "$newest" ]; then age_of "$1"; else echo $(( $(date +%s) - ${newest%.*} )); fi
        }

        # Starts a zone's count when nothing in it was ever stamped (made before stamps, or by another ILD): true when it did, and
        # the zone is left alone on this pass. What no stamp says cannot be told from a repository in use.
        seed_zone() {
          if [ -z "$(find "$1" -maxdepth 4 -type f \( -path '*/used/*' -o -path "$1/.seen" \) -print -quit 2>/dev/null)" ]; then unlink_link "$1/.seen"; ( set -C; : > "$1/.seen" ) 2>/dev/null || touch -h -- "$1/.seen"; return 0; fi
          return 1
        }

        # One store: the root of the agents' or toolchains' zone, or one folder of a repository's.
        prune_store() {
          local root="$1" unused_days="$2" refs m base stamp d key bytes l
          [ -d "$root" ] || return 0
          clear_trash "$root"
          unlink_link "$root/.store.lock"; exec 7>>"$root/.store.lock"
          if ! flock -x -w "${ILD_PRUNE_LOCK_SECONDS:-5}" 7; then
            echo "ild: $root is being installed into; it is pruned at the next pass" >&2
            exec 7>&-
            return 0
          fi
          refs="$(mktemp)"
          cat "$keep_refs" > "$refs"

          # What was not asked for in the unused period goes with its manifest; a store from before the stamps starts counting now.
          if [ "$unused_days" -gt 0 ]; then
            for m in "$root"/manifests/*.json; do
              [ -e "$m" ] || continue
              base="$(basename "$m" .json)"; stamp="$(stamp_for "tool-$base")"
              if [ ! -e "$stamp" ]; then touch_used "tool-$base"
              elif [ "$(age_of "$stamp")" -gt $(( unused_days * 86400 )) ]; then
                remove_path "$m"; rm -f -- "$m.lock" "$stamp"
              fi
            done
          fi

          for m in "$root"/manifests/*.json; do
            [ -e "$m" ] || continue
            if ! jq -r '(.path // [])[], ((.env // {}) | to_entries[] | .value) | select(type == "string")' "$m" >> "$refs"; then
              echo "ild: $m cannot be read, so $root is not pruned" >&2
              rm -f -- "$refs"; exec 7>&-
              return 0
            fi
          done
          # A kept agent's wrapper starts it on the Node it names, which may be older than the one the manifests name now.
          for d in "$root"/agents/*/*/; do
            d="${d%/}"
            if [ -d "$d/wrap" ] && referenced "$d"; then
              find "$d/wrap" -type f -exec sed -n 's/^exec "\([^"]*\/node\)" .*/\1/p' {} + >> "$refs"
            fi
          done

          # A path may go through a symlink (mise's installs/node/24), and the folder it leads to is as much in use.
          while IFS= read -r d; do [ -e "$d" ] && readlink -f -- "$d" >> "$refs"; done < <(sort -u "$refs") || true

          if [ -d "$root/mise/installs" ]; then
            while IFS= read -r -d '' d; do
              if ! referenced "$d" && [ "$(age_of "$d")" -gt "$supersede_grace" ]; then remove_path "$d"; fi
            done < <(find "$root/mise/installs" -mindepth 2 -maxdepth 2 -type d ! -name ".trash-*" -print0)
            find "$root/mise/installs" -mindepth 2 -maxdepth 2 -xtype l -delete
            find "$root/mise/installs" -mindepth 1 -maxdepth 1 -type d -empty -delete
          fi

          if [ -d "$root/nuget-credprovider" ]; then
            while IFS= read -r -d '' d; do
              if ! referenced "$d" && [ "$(age_of "$d")" -gt "$supersede_grace" ]; then remove_path "$d"; rm -f -- "$d.lock"; fi
            done < <(find "$root/nuget-credprovider" -mindepth 2 -maxdepth 2 -type d ! -name ".trash-*" -print0)
            for l in "$root"/nuget-credprovider/*/*.lock; do
              [ -e "$l" ] && [ ! -e "${l%.lock}" ] && rm -f -- "$l"
            done
            find "$root/nuget-credprovider" -mindepth 1 -maxdepth 1 -type d -empty -delete
          fi

          if [ -d "$root/agents" ]; then
            while IFS= read -r -d '' d; do
              referenced "$d" && continue
              key="$(basename "$(dirname "$d")")"; base="agent-$key-$(basename "$d")"; stamp="$(stamp_for "$base")"
              if [ ! -e "$stamp" ]; then touch_used "$base"
              elif [ "$(age_of "$stamp")" -gt "$supersede_grace" ]; then remove_path "$d"; rm -f -- "$d.lock" "$stamp"
              fi
            done < <(find "$root/agents" -mindepth 2 -maxdepth 2 -type d ! -name ".trash-*" -print0)
            find "$root/agents" -mindepth 1 -maxdepth 1 -type d -empty -delete
          fi

          # The caches only serve an install, and one cannot be running: this holds the store.
          for d in "$root/cache/mise" "$root/cache/npm"; do
            if [ -d "$d" ] && [ ! -L "$d" ] && [ -n "$(ls -A "$d")" ]; then
              bytes="$(size_of "$d")"
              chmod -R u+w -- "$d" 2>/dev/null || true
              find "$d" -mindepth 1 -delete
              emit_removed "$d" "${bytes:-0}"
            fi
          done

          rm -f -- "$refs"
          exec 7>&-
        }

        # Removes a folder whose lock the caller holds. It is moved aside first: an installer waiting for the lock then finds the
        # folder gone (its lock is not the folder's any more) and makes a fresh one, rather than installing into a tree being deleted.
        remove_whole() {
          local d="$1" trash bytes
          trash="${d%/*}/.trash-$$-$(basename "$d")"
          bytes="$(size_of "$d")"
          mv -- "$d" "$trash"
          if [ ! -L "$trash" ]; then chmod -R u+w -- "$trash" 2>/dev/null || true; fi
          rm -rf -- "$trash"
          emit_removed "$d" "${bytes:-0}"
        }

        # What a killed or failed prune left moved aside, wherever in a store it was.
        clear_trash() {
          find "$1" -mindepth 1 -maxdepth 4 -name '.trash-*' -type d -prune -exec chmod -R u+w -- {} + 2>/dev/null || true
          find "$1" -mindepth 1 -maxdepth 4 -name '.trash-*' -prune -exec rm -rf -- {} + 2>/dev/null || true
        }

        # A repository's zone: a folder per set of specs, each a store of its own. A folder nothing has asked for in the
        # unused period goes whole; the others are pruned like any store.
        prune_folders() {
          local top="$1" unused_days="$2" d refs="$keep_refs"
          clear_trash "$top"
          for d in "$top"/*/; do
            d="${d%/}"
            # A folder is only ever a real directory: a link in a repository's zone could lead into another repository's.
            [ -d "$d" ] && [ ! -L "$d" ] || continue
            if [ "$unused_days" -gt 0 ] && [ ! -e "$d/used" ]; then mkdir -p "$d/used"; touch "$d/used/.seen"; fi
            if [ "$unused_days" -gt 0 ] && ! referenced "$d" && [ "$(idle_for "$d")" -gt $(( unused_days * 86400 )) ]; then
              unlink_link "$d/.store.lock"; exec 7>>"$d/.store.lock"
              if flock -x -w "${ILD_PRUNE_LOCK_SECONDS:-5}" 7; then
                # What an install that held the folder just stamped counts: asked again now that nothing else can.
                if ! referenced "$d" && [ "$(idle_for "$d")" -gt $(( unused_days * 86400 )) ]; then remove_whole "$d"; fi
              else
                echo "ild: $d is being installed into; it is pruned at the next pass" >&2
              fi
              exec 7>&-
            else
              prune_store "$d" "$unused_days"
            fi
          done
        }

        # Empties a zone of a repository ILD no longer has: each folder of a set of specs under its own lock, as any removal of one.
        empty_zone() {
          local zone="$1" f
          while IFS= read -r -d '' f; do
            # An install script may leave its folder read-only, and the lock is made inside it.
            chmod u+w -- "$f" 2>/dev/null || true
            unlink_link "$f/.store.lock"; exec 7>>"$f/.store.lock"
            if flock -x -w "${ILD_PRUNE_LOCK_SECONDS:-5}" 7; then remove_whole "$f"; else echo "ild: $f is being installed into; it is pruned at the next pass" >&2; fi
            exec 7>&-
          done < <(find "$zone" -mindepth 1 -maxdepth 1 -type d -print0)
          find "$zone" -mindepth 1 -maxdepth 1 ! -type d -delete
        }

        # The zone of a repository or listed tool's install ILD no longer has and no container mounts, which nothing has asked for in the unused period:
        # emptied, and said so, for ILD to delete its volume (which fails while an installer has it mounted).
        prune_orphan_zone() {
          local zone="$1" unused_days="$2"
          clear_trash "$zone"
          if [ "$unused_days" -le 0 ] || seed_zone "$zone" || [ "$(idle_for "$zone")" -le $(( unused_days * 86400 )) ]; then return 0; fi
          empty_zone "$zone" || echo "ild: $zone could not be emptied; it is tried again at the next pass" >&2
          if [ -z "$(find "$zone" -mindepth 1 -maxdepth 1 -print -quit)" ]; then jq -cn --arg path "$zone" '{kind: "zone", path: $path, bytes: 0}'; fi
        }

        # Every repository zone, or listed tool's, when the claim is mounted at its repo-tools or user-tools folder: one not named live
        # (ILD no longer has it, and no pod mounts it) and not asked for in the unused period is emptied and removed; the others are only listed, for
        # ILD to prune each through a mount of its own, as a run has it. One named in $gone, which ILD made and let go, is removed
        # whatever its age, and listed if it stays.
        prune_zones() {
          local top="$1" unused_days="$2" d name; shift 2
          clear_trash "$top"
          for d in "$top"/*/; do
            d="${d%/}"; name="$(basename "$d")"
            [ -d "$d" ] && [ ! -L "$d" ] || continue
            if [[ " ${gone[*]} " = *" $name "* ]]; then
              empty_zone "$d" || echo "ild: $d could not be emptied; it is tried again at the next pass" >&2
              if rmdir "$d" 2>/dev/null; then emit_removed "$d" 0; else jq -cn --arg id "$name" '{kind: "present", id: $id}'; fi
              continue
            fi
            case " $* " in
              *" $name "*) jq -cn --arg id "$name" '{kind: "present", id: $id}' ;;
              *) if [ "$unused_days" -gt 0 ] && ! seed_zone "$d" && [ "$(idle_for "$d")" -gt $(( unused_days * 86400 )) ]; then
                   empty_zone "$d" || echo "ild: $d could not be emptied; it is tried again at the next pass" >&2
                   rmdir "$d" 2>/dev/null && emit_removed "$d" 0 || true
                 fi ;;
            esac
          done
        }

        # -- What the store holds ----------------------------------------------------------------------------------------------
        # With ILD_TOOLS_HELD set, an install or prune ends by printing what it left, for Settings → Tools: one
        # {"kind":"held","dir","items":[{"type","name","version","path","asked","named","bytes"}],"other"} per store or listed
        # tool's zone, then {"kind":"held-end"}. Sizes are null where not measured; so is "other", the caches, which an install measures only while none is saved.
        # A repository writes its own zone, so nothing reached through a link is measured.

        held_time() { if [ -e "$1" ] && [ ! -L "$1" ]; then stat -c %Y -- "$1"; fi; }

        # The size of a folder, while the time for measuring lasts; nothing after that, so that the list itself still gets out.
        held_size() {
          local left=$(( held_size_seconds - SECONDS ))
          if [ "$left" -gt 0 ]; then size_of "$1" "$left"; fi
        }

        held_item() {
          jq -cn --arg type "$1" --arg name "$2" --arg version "$3" --arg path "$4" --arg asked "$5" --argjson named "$6" --arg bytes "$7" \
            '{type: $type, name: $name, version: $version, path: $path, asked: ($asked | tonumber? // null), named: $named, bytes: ($bytes | tonumber? // null)}'
        }

        # One store. $2 is "all" to measure everything, else only what $held_fresh names, and what $held_sized does not, is.
        held_store() {
          local dir="$1" measure="$2" items m d spec version path asked bytes key base other="" size real
          local -A name=() ver=() when=() named=() new=()
          items="$(mktemp)"
          real="$(readlink -f -- "$dir")"
          sized() { case $'\n'"${held_sized:-}"$'\n' in *$'\n'"$1"$'\n'*) ;; *) return 1 ;; esac; }
          for m in "$dir"/manifests/*.json; do
            [ -f "$m" ] && [ ! -L "$m" ] && [ ! -L "$dir/manifests" ] || continue
            IFS=$'\t' read -r spec version path < <(jq -r --arg installs "$dir/mise/installs/" '
              [.spec, .version, ([(.path // [])[], ((.env // {}) | .[])] | map(select(type == "string" and startswith($installs))
                | $installs + (.[($installs | length):] | split("/") | .[0:2] | join("/"))) | .[0] // "")] | @tsv' "$m" 2>/dev/null) || continue
            [ -n "$spec" ] && [ -n "$version" ] || continue
            [ -n "$path" ] || path="$m"
            base="$(basename "$m" .json)"
            asked="$(held_time "$dir/used/$(printf 'tool-%s' "$base" | tr -c 'A-Za-z0-9._@-' '_')")"
            name[$path]="${spec%@*}"; ver[$path]="$version"; named[$path]=true
            if [ "${asked:-0}" -gt "${when[$path]:-0}" ]; then when[$path]="$asked"; fi
            case $'\n'"${held_fresh:-}"$'\n' in *$'\n'"$m"$'\n'*) new[$path]=1 ;; esac
          done
          if [ -d "$dir/mise/installs" ] && [ ! -L "$dir/mise" ] && [ ! -L "$dir/mise/installs" ]; then
            while IFS= read -r -d '' d; do
              [ -z "${named[$d]:-}" ] || continue
              name[$d]="$(basename "$(dirname "$d")")"; ver[$d]="$(basename "$d")"; named[$d]=false; when[$d]="$(held_time "$d")"
            done < <(find "$dir/mise/installs" -mindepth 2 -maxdepth 2 -type d ! -name ".*" -print0)
          fi
          for path in "${!named[@]}"; do
            bytes=""
            # A manifest names the path, and a parent of it may be a link: only what is where it says is measured.
            if [ -d "$path" ] && [ "$(readlink -f -- "$path")" = "$real${path#"$dir"}" ] && { [ "$measure" = all ] || [ -n "${new[$path]:-}" ] || ! sized "$path"; }; then bytes="$(held_size "$path")"; fi
            held_item tool "${name[$path]}" "${ver[$path]}" "$path" "${when[$path]:-}" "${named[$path]}" "$bytes" >> "$items"
          done
          if [ -d "$dir/agents" ] && [ ! -L "$dir/agents" ]; then
            while IFS= read -r -d '' d; do
              [ -e "$d/.ild-complete" ] || continue
              key="$(basename "$(dirname "$d")")"; version="$(basename "$d")"
              asked="$(held_time "$dir/used/$(printf 'agent-%s-%s' "$key" "$version" | tr -c 'A-Za-z0-9._@-' '_')")"
              bytes=""
              case $'\n'"${held_fresh:-}"$'\n' in *$'\n'"$d"$'\n'*) bytes="$(held_size "$d")" ;; esac
              if [ -z "$bytes" ] && { [ "$measure" = all ] || ! sized "$d"; }; then bytes="$(held_size "$d")"; fi
              held_item agent "$key" "$version" "$d" "$asked" true "$bytes" >> "$items"
            done < <(find "$dir/agents" -mindepth 2 -maxdepth 2 -type d ! -name ".*" -print0)
          fi
          # The caches grow large and an install has someone waiting for it: once they have a size, only a prune measures them.
          if [ "$measure" = all ] || ! sized "$dir"; then
            other=0
            for d in "$dir/cache" "$dir/nuget-credprovider"; do
              if [ -d "$d" ] && [ ! -L "$d" ]; then
                size="$(held_size "$d")"
                if [ -z "$size" ]; then other=""; break; fi
                other=$(( other + size ))
              fi
            done
          fi
          jq -cs --arg dir "$dir" --arg other "$other" '{kind: "held", dir: $dir, items: ., other: ($other | tonumber? // null)}' "$items"
          rm -f -- "$items"
        }

        # The zone of one version of a listed tool.
        held_user() {
          held_item usertool "" "" "$1" "" true "$(held_size "$1")" | jq -c --arg dir "$1" '{kind: "held", dir: $dir, items: [.], other: 0}'
        }

        held_folders() {
          local d
          for d in "$1"/*/; do
            d="${d%/}"
            if [ -d "$d" ] && [ ! -L "$d" ]; then held_store "$d" "$2"; fi
          done
        }

        # $1 says what $2 is: a store (measured as $3 says), a repository's zone, an orphan's zone, every zone of a kind (of
        # which the live repositories' ones, the other arguments, are listed by their own prune) or a listed tool's.
        held_list() {
          local mode="$1" top="$2" measure="$3" d; shift 3
          case "$mode" in
            store) held_store "$top" "$measure" ;;
            folders) held_folders "$top" "$measure" ;;
            orphan) if [ -e "$top/current" ] || [ -L "$top/current" ]; then held_user "$top"; else held_folders "$top" "$measure"; fi ;;
            zones)
              for d in "$top"/*/; do
                d="${d%/}"
                [ -d "$d" ] && [ ! -L "$d" ] || continue
                if [ -e "$d/current" ] || [ -L "$d/current" ]; then held_user "$d"
                elif [[ " $* " != *" $(basename "$d") "* ]]; then held_folders "$d" "$measure"
                fi
              done ;;
            user) held_user "$top" ;;
          esac
          echo '{"kind":"held-end"}'
        }

        # Lists in a shell of its own, with a time limit: nothing here changes how the install or prune ends. A run or chat
        # waits for the install of a store ($3 is new), so that one gets seconds.
        list_held() {
          [ -n "${ILD_TOOLS_HELD:-}" ] || return 0
          local limit=300 sizes=240
          if [ "$3" = new ]; then limit=10; sizes=5; fi
          held_fresh="$(printf '%s\n' "${fresh[@]}")" held_sized="${ILD_TOOLS_SIZED:-}" held_size_seconds="${ILD_TOOLS_HELD_SIZE_SECONDS:-$sizes}" \
            timeout -k 2 "${ILD_TOOLS_HELD_SECONDS:-$limit}" bash -c \
            "set -euo pipefail; shopt -s inherit_errexit; $(declare -f whole_number size_of held_time held_size held_item held_store held_user held_folders held_list)"$'\n''held_list "$@"' \
            bash "$@" || echo "ild: what the store holds could not be listed" >&2
        }

        if [ "${1:-}" = prune ]; then
          shift
          unused_days=0; mode=store; live=(); gone=(); kept=()
          for arg in "$@"; do
            case "$arg" in
              unused-days=*) unused_days="${arg#unused-days=}" ;;
              folders) mode=folders ;;
              orphan) mode=orphan ;;
              zones) mode=zones ;;
              live=*) live+=("${arg#live=}") ;;
              gone=*) gone+=("${arg#gone=}") ;;
              used=*) kept+=("${arg#used=}") ;;
            esac
          done
          [[ "$unused_days" =~ ^[0-9]+$ ]] || { echo "ild: unused-days is '$unused_days', not a number of days" >&2; exit 2; }
          keep_refs="$(mktemp)"
          printf '%s\n' "${ILD_KEEP:-}" > "$keep_refs"
          for arg in "${kept[@]}"; do keep_agent "$arg"; done
          case "$mode" in
            store) prune_store "$root" "$unused_days" ;;
            folders) prune_folders "$root" "$unused_days" ;;
            orphan) prune_orphan_zone "$root" "$unused_days" ;;
            zones) prune_zones "$root" "$unused_days" "${live[@]}" ;;
          esac
          rm -f -- "$keep_refs"
          list_held "$mode" "$root" all "${live[@]}"
          exit 0
        fi

        # -- Tools listed in Settings ----------------------------------------------------------------------------------------
        # `usertool` mode: $root is the zone of one version of one tool, mounted alone. The tool is in $root/current, a path that
        # is the same for every version. Success prints {"kind":"userTool","version","path":[…],"env":{…}}.

        # A tool mise installs, by its spec; current links to where mise put it. With a version installed, only a newer one is installed.
        user_tool_mise() {
          local spec="$1" install="$1" m="$root/tool.json" latest="" real retry=""
          if [ -n "${ILD_TOOL_INSTALLED:-}" ]; then
            if ! is_exact "$spec"; then latest="$(newer_version "$spec" "${ILD_TOOL_INSTALLED_VERSION:-}")" || exit 1; fi
            if [ -n "$latest" ]; then
              install="${spec%@*}@$latest"
            elif [ -n "${ILD_TOOL_LACKS_PROVIDER:-}" ]; then
              # The same version again: it replaces the installed one only if the credential provider comes with it.
              install="${spec%@*}@$ILD_TOOL_INSTALLED_VERSION" retry=1
            else
              exit 200
            fi
          fi
          mise install "$install" >&2
          write_manifest "$install" "$spec" "$m"
          if [ "${spec%@*}" = dotnet ]; then add_nuget_provider "$m" >&2; fi
          if [ -n "$retry" ] && [ "$(jq -r '.nuget // false' "$m")" != true ]; then exit 200; fi
          real="$(readlink -f "$(mise where "$install")")"
          ln -sfn "${real#"$root"/}" "$root/current"
          # mise names an install by aliases of its own too (installs/terraform/latest), on PATH and in variables.
          jq -c --arg current "$root/current" '
            def stable: if type != "string" then . else . as $value
              | (first($ARGS.positional[] | select(. as $name | $value == $name or ($value | startswith($name + "/")))) // null) as $name
              | if $name then $current + .[($name | length):] else . end end;
            .path |= map(stable) | .env |= map_values(stable) | . + {kind: "userTool"}' "$m" \
            --args "$real" $(find "${real%/*}" -mindepth 1 -maxdepth 1 -type l -lname "*${real##*/}")
        }

        # A tool its own script (ILD_TOOL_SCRIPT) installs into ILD_TOOL_DIR, with its programs in the folder ILD_TOOL_BIN of it.
        user_tool_script() {
          local script bin version status=0
          export ILD_TOOL_DIR="$root/current" ILD_TOOL_INSTALLED_VERSION="${ILD_TOOL_INSTALLED_VERSION:-}" ILD_TOOL_VERSION_FILE
          ILD_TOOL_VERSION_FILE="$(mktemp)"; script="$(mktemp)"
          printf '%s\n' "${ILD_TOOL_SCRIPT:-}" > "$script"
          mkdir -p "$ILD_TOOL_DIR"
          set +e
          (cd /tmp && exec bash -euo pipefail "$script") >&2
          status=$?
          set -e
          if [ "$status" -eq 200 ]; then
            if [ -n "${ILD_TOOL_INSTALLED:-}" ]; then exit 200; fi
            echo "the script said nothing is newer (exit 200), but no version is installed" >&2; exit 1
          fi
          if [ "$status" -ne 0 ]; then echo "the install script failed with exit code $status" >&2; exit 1; fi
          bin="$ILD_TOOL_DIR${ILD_TOOL_BIN:+/$ILD_TOOL_BIN}"
          if [ ! -d "$bin" ]; then echo "the script made no folder ${ILD_TOOL_BIN:-.} in ILD_TOOL_DIR, which should hold the programs" >&2; exit 1; fi
          version="$(head -n 1 "$ILD_TOOL_VERSION_FILE" 2>/dev/null | tr -d '\r' | cut -c 1-100 || true)"
          jq -cn --arg path "$bin" --arg version "$version" '{kind: "userTool", version: $version, path: [$path], env: {}}'
        }

        # What a failed install, or one with nothing newer, left in its zone goes at once.
        empty_unused_zone() {
          local status=$?
          if [ "$status" -ne 0 ]; then
            chmod -R u+w -- "$root" 2>/dev/null || true
            find "$root" -mindepth 1 -delete 2>/dev/null || true
          fi
          exit "$status"
        }

        # Says that something asked for the zone now; pruning removes one nothing has asked for in a long while.
        stamp_zone() { mkdir -p "$root/used"; touch "$root/used/.stamp"; }

        if [ "${1:-}" = usertool ]; then
          case "$2" in
            check) [ -e "$root/current" ] || exit 3 ;;
            mise) trap empty_unused_zone EXIT; user_tool_mise "$3" ;;
            script) trap empty_unused_zone EXIT; user_tool_script ;;
          esac
          stamp_zone
          list_held user "$root" all
          exit 0
        fi

        # Held shared while installing: a prune takes it exclusively, so it never removes what an install is about to name. A prune
        # that removed the folder while this waited left a lock nobody else sees; take the new one. Opened for reading too: NFS
        # refuses a shared lock on a descriptor that is only open for writing (EBADF).
        while :; do
          mkdir -p "$root"
          unlink_link "$root/.store.lock"; exec 7<>"$root/.store.lock"; flock -s 7
          [ "$(stat -L -c %i "$root/.store.lock" 2>/dev/null || true)" = "$(stat -L -c %i /proc/self/fd/7)" ] && break
        done
        mkdir -p "$root/manifests" "$root/agents" "$root/cache"

        agent_node=""
        for arg in "$@"; do
          case "$arg" in
            agentnode=*) spec="${arg#agentnode=}"; ensure_tool "$spec"; agent_node="$(jq -r '.path[0]' "$(manifest_for "$spec")")"; jq -c '. + {kind: "agentnode"}' "$(manifest_for "$spec")" ;;
            tool=*) spec="${arg#tool=}"; ensure_tool "$spec"; jq -c '. + {kind: "tool"}' "$(manifest_for "$spec")" ;;
            agent=*) IFS='|' read -r key package version bin <<< "${arg#agent=}"; ensure_agent "$key" "$package" "$version" "$bin" ;;
            release=*)
              release="${arg#release=}"
              ensure_release_agent "$(jq -r .key <<< "$release")" "$(jq -r .manifest <<< "$release")" "$(jq -r .version <<< "$release")" \
                "$(jq -r .bin <<< "$release")" "$(jq -r .entry <<< "$release")" ;;
            used=*) keep_agent "${arg#used=}" ;;
          esac
        done
        exec 7>&-
        list_held store "$root" new
        """;

    /// <summary>The environment the script's output names, toolchains in the order asked, then agents.</summary>
    public static RunToolEnvironment Parse(string output, string? root = null)
    {
        var prefixes = root is null ? new[] { Root + "/", ToolchainsRoot + "/", RepositoryToolsRoot + "/" } : [root.TrimEnd('/') + "/"];
        var tools = new List<(string Spec, List<string> Path, Dictionary<string, string> Env, string Version)>();
        var agents = new List<(string Key, List<string> Path, string Version)>();
        var fallback = new List<string>();
        foreach (var item in JsonLines(output))
        {
            var path = item["path"] is JsonArray entries
                ? entries.Select(e => e?.GetValue<string>()).OfType<string>().Where(p => prefixes.Any(prefix => p.StartsWith(prefix, StringComparison.Ordinal))).ToList()
                : [];
            var version = item["version"]?.GetValue<string>() ?? "?";
            switch (item["kind"]?.GetValue<string>())
            {
                case "tool":
                    var env = item["env"] is JsonObject vars
                        ? vars.Where(v => v.Value is JsonValue).ToDictionary(v => v.Key, v => v.Value!.ToString(), StringComparer.Ordinal)
                        : new Dictionary<string, string>(StringComparer.Ordinal);
                    tools.Add((item["spec"]?.GetValue<string>() ?? "?", path, env, version));
                    break;
                case "agent":
                    agents.Add((item["key"]?.GetValue<string>() ?? "?", path, version));
                    break;
                case "agentnode":
                    fallback.AddRange(path);
                    break;
            }
        }

        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var tool in tools)
            foreach (var (name, value) in tool.Env)
                variables.TryAdd(name, value);
        var first = tools.SelectMany(t => t.Path).Concat(agents.SelectMany(a => a.Path)).Distinct(StringComparer.Ordinal).ToList();
        return new RunToolEnvironment(
            first,
            variables,
            tools.Select(t => $"{t.Spec.Split('@')[0]}@{t.Version}").Concat(agents.Select(a => $"{a.Key}@{a.Version}")).ToList(),
            fallback.Except(first, StringComparer.Ordinal).ToList());
    }
}
