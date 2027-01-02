using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using ILD.Core.Services.Implementations.PackageFeeds;
using ILD.Core.Services.RunHosts.Local;
using ILD.Core.Services.RunHosts.Tools;

namespace ILD.Tests;

/// <summary>
/// The store's install script itself, run by bash against a fake mise and npm, so what it does with their answers,
/// and with a failure, is checked without downloading anything. Needs bash, jq and flock, as the runner image has.
/// </summary>
public sealed class RunToolStoreScriptTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ild-tool-script-").FullName;
    private string Root => Path.Combine(_dir, "store");
    private string Bin => Path.Combine(_dir, "bin");
    private string Log => Path.Combine(_dir, "installs.log");
    private string EnvLog => Path.Combine(_dir, "env.log");
    private string LatestLog => Path.Combine(_dir, "latest.log");
    private string Feed => Path.Combine(_dir, "feed");
    private string ProviderPackage => Path.Combine(Feed, $"microsoft.artifacts.credentialprovider.nuget.tool.{ProviderVersion}.nupkg");
    private const string ProviderVersion = "7.8.9-test";

    public RunToolStoreScriptTests()
    {
        Directory.CreateDirectory(Bin);
        Directory.CreateDirectory(Feed);
        File.WriteAllText(ProviderPackage, "");
        // mise: node@99 does not exist; any other version installs as <version>.0.
        WriteExecutable("mise", """
            #!/bin/bash
            cmd=$1; shift
            [ "$cmd" = env ] && shift
            age=; [ "$1" = --json ] && shift
            if [ "$1" = --minimum-release-age ]; then age=${2%d}; shift 2; fi
            spec=$1; name=${spec%@*}; ver=${spec##*@}; real=$ver; [ "$ver" = latest ] && real=1; dir="$MISE_DATA_DIR/installs/$name/$real.0"
            case "$cmd" in
              install) [ "$spec" = node@99 ] && { echo "mise ERROR 404 Not Found for $spec" >&2; exit 1; }
                       mkdir -p "$dir/bin"; echo "$spec" >> "$FAKE_LOG"
                       # The agents' Node answers for the CLI it is given, as a start of one with --version does.
                       [ "$name" = node ] && { printf '#!/bin/sh\necho 1.0.0\n' > "$dir/bin/node"; chmod +x "$dir/bin/node"; }
                       echo "mise $HTTPS_PROXY $https_proxy $ALL_PROXY $NODE_USE_ENV_PROXY" >> "$FAKE_ENV" ;;
              latest) echo "$spec" >> "$FAKE_LATEST_LOG"; [ -n "${FAKE_LATEST_FAIL:-}" ] && exit 1; if [ -n "$age" ] && [ -n "${FAKE_RELEASES:-}" ]; then
                       { for r in ${FAKE_RELEASES//,/ }; do [ "${r##*:}" -ge "$age" ] && echo "${r%%:*}"; done; for u in ${FAKE_UNDATED//,/ }; do echo "$u"; done; } | sort -V | tail -1
                     else echo "${FAKE_LATEST:-$ver}"; fi ;;
              ls-remote) echo "$spec" >> "$FAKE_LATEST_LOG.ls"; [ -n "${FAKE_LS_FAIL:-}" ] && exit 1
                     [ "$ver" = latest ] && { echo '[]'; exit 0; }
                     { for r in ${FAKE_RELEASES//,/ }; do printf '{"version":"%s","created_at":"%s"}\n' "${r%%:*}" "$(date -u -d "@$(( $(date +%s) - ${r##*:} * 86400 - 3600 ))" +"%Y-%m-%dT%H:%M:%S${FAKE_ZONE-.0Z}")"; done
                       for u in ${FAKE_UNDATED//,/ }; do printf '{"version":"%s"}\n' "$u"; done; } | jq -cs . ;;

              where) echo "$dir" ;;
              env) on_path="$dir"; [ -n "${FAKE_ALIAS:-}" ] && { ln -sfn "./$real.0" "${dir%/*}/$FAKE_ALIAS"; on_path="${dir%/*}/$FAKE_ALIAS"; }
                   printf '{"PATH":"%s/bin:%s","FOO_HOME":"%s","MISE_SHELL":"bash"}' "$on_path" "$PATH" "$dir" ;;
            esac
            """);
        // npm install <pkg>@<version> --prefix <dir>: a node CLI named pi.
        WriteExecutable("npm", """
            #!/bin/bash
            prefix=$(printf '%s\n' "$@" | grep -A1 -x -- --prefix | tail -1)
            mkdir -p "$prefix/node_modules/pkg" "$prefix/node_modules/.bin"
            printf '#!/usr/bin/env node\n' > "$prefix/node_modules/pkg/cli.js"
            ln -sf ../pkg/cli.js "$prefix/node_modules/.bin/pi"
            echo "npm $2" >> "$FAKE_LOG"
            echo "npm $HTTPS_PROXY $https_proxy $ALL_PROXY $NODE_USE_ENV_PROXY" >> "$FAKE_ENV"
            """);
        // dotnet: the SDK version FAKE_SDK names; `tool install … --tool-path <dir>` leaves the provider's command there,
        // when the folder --source names holds the package at the version asked for.
        WriteExecutable("dotnet", """
            #!/bin/bash
            case "$1" in
              --version) echo "${FAKE_SDK:-10.0.100}" ;;
              tool) dir=$(printf '%s\n' "$@" | grep -A1 -x -- --tool-path | tail -1)
                    ver=$(printf '%s\n' "$@" | grep -A1 -x -- --version | tail -1)
                    src=$(printf '%s\n' "$@" | grep -A1 -x -- --source | tail -1)
                    [ -e "$src/microsoft.artifacts.credentialprovider.nuget.tool.$ver.nupkg" ] || { echo "no $ver in $src" >&2; exit 1; }
                    mkdir -p "$dir"; printf '#!/bin/sh\n' > "$dir/nuget-plugin-microsoft-artifacts-credential-provider"
                    chmod +x "$dir/nuget-plugin-microsoft-artifacts-credential-provider"; echo "credprovider $ver" >> "$FAKE_LOG" ;;
            esac
            """);
        // curl -o <file> <url>: nuget.org's download, refused when FAKE_CURL_FAIL is set.
        WriteExecutable("curl", """
            #!/bin/bash
            out=$(printf '%s\n' "$@" | grep -A1 -x -- -o | tail -1)
            echo "curl ${@: -1}" >> "$FAKE_LOG.curl"
            [ -n "${FAKE_CURL_FAIL:-}" ] && { echo "curl: (56) CONNECT tunnel failed, response 403" >&2; exit 56; }
            printf 'package' > "$out"
            """);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private void WriteExecutable(string name, string content)
    {
        var path = Path.Combine(Bin, name);
        File.WriteAllText(path, content.Replace("\r\n", "\n") + "\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static readonly ConcurrentDictionary<string, bool> Found = new();

    private static bool Has(string tool) => Found.GetOrAdd(tool, Probe);

    private static bool Probe(string tool)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("bash", ["-c", $"command -v {tool}"]) { RedirectStandardOutput = true })!;
            p.WaitForExit();
            return p.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    // The script looks for musl in /lib, which a test cannot change; it runs a copy of the script that looks here instead.
    private string? _muslGlob;
    private string? _sdk;
    private string _checksum = Convert.ToHexStringLower(SHA256.HashData("package"u8));
    private IReadOnlyDictionary<string, string> _environment = new Dictionary<string, string>();

    private (int ExitCode, string StdOut, string StdErr) Run(params string[] arguments) => RunWithPath(null, arguments);

    private (int ExitCode, string StdOut, string StdErr) RunWithPath(string? onlyPath, params string[] arguments)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && Has("jq") && Has("flock"), "needs Linux with bash, jq and flock");
        var psi = new ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "-c", ScriptText(), "bash" }.Concat(arguments)) psi.ArgumentList.Add(a);
        psi.Environment["PATH"] = onlyPath ?? $"{Bin}:{Environment.GetEnvironmentVariable("PATH")}";
        psi.Environment["ILD_TOOLS_ROOT"] = Root;
        psi.Environment["MISE_DATA_DIR"] = Path.Combine(Root, "mise");
        psi.Environment["FAKE_LOG"] = Log;
        psi.Environment["FAKE_ENV"] = EnvLog;
        psi.Environment["FAKE_LATEST_LOG"] = LatestLog;
        psi.Environment["ILD_CREDPROVIDER_FEED"] = Feed;
        foreach (var (name, value) in _environment) psi.Environment[name] = value;
        if (_sdk is not null) psi.Environment["FAKE_SDK"] = _sdk;
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (process.ExitCode, stdout.Result, stderr.Result);
    }

    private string ScriptText()
    {
        var script = RunToolStore.InstallScript.Replace("\r\n", "\n");
        // The pinned checksum is the real package's; here it is that of what the fake curl writes.
        const string pin = "credprovider_sha256=";
        var at = script.IndexOf(pin, StringComparison.Ordinal) + pin.Length;
        script = script[..at] + _checksum + script[(at + 64)..];
        if (_muslGlob is null) return script;
        Assert.Contains("'/lib/*musl*'", script);
        return script.Replace("'/lib/*musl*'", $"'{_muslGlob}'");
    }

    private string[] Downloads() => File.Exists(Log + ".curl") ? File.ReadAllLines(Log + ".curl") : [];

    private string[] Installs() => File.Exists(Log) ? File.ReadAllLines(Log) : [];

    [Fact]
    public void A_toolchain_is_installed_once_and_its_manifest_names_its_path_and_variables()
    {
        var first = Run("tool=node@20");
        var second = Run("tool=node@20");

        Assert.Equal(0, first.ExitCode);
        Assert.Equal(first.StdOut, second.StdOut);
        Assert.Equal(["node@20"], Installs());
        var line = JsonNode.Parse(first.StdOut.Trim())!;
        Assert.Equal("tool", line["kind"]!.GetValue<string>());
        Assert.Equal("20.0", line["version"]!.GetValue<string>());
        Assert.Equal([$"{Root}/mise/installs/node/20.0/bin"], line["path"]!.AsArray().Select(p => p!.GetValue<string>()));
        Assert.Equal($"{Root}/mise/installs/node/20.0", line["env"]!["FOO_HOME"]!.GetValue<string>());
        Assert.Null(line["env"]!["MISE_SHELL"]);
    }

    [Fact]
    public void The_proxy_variables_of_the_installer_reach_mises_and_npms_environment()
    {
        _environment = AgentIsolation.EgressProxyEnvironment("http://installer:agents@ild.example:3128");

        var result = Run("agentnode=node@24", "agent=pi|@earendil-works/pi-coding-agent|1.5.0|pi");

        Assert.True(result.ExitCode == 0, result.StdErr);
        const string seen = "http://installer:agents@ild.example:3128 http://installer:agents@ild.example:3128 http://installer:agents@ild.example:3128 1";
        Assert.Equal([$"mise {seen}", $"npm {seen}"], File.ReadAllLines(EnvLog));
    }

    [Fact]
    public void A_toolchain_that_cannot_be_installed_stops_the_script_and_leaves_no_manifest()
    {
        var result = Run("tool=node@99", "tool=python@3.12");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("404 Not Found for node@99", result.StdErr);
        Assert.Equal("", result.StdOut.Trim());
        Assert.DoesNotContain(Installs(), i => i.StartsWith("python", StringComparison.Ordinal));
        Assert.False(File.Exists(Path.Combine(Root, "manifests", "node@99.json")) && new FileInfo(Path.Combine(Root, "manifests", "node@99.json")).Length > 0);
    }

    [Fact]
    public void An_agent_is_installed_once_at_its_version_with_a_wrapper_that_starts_it_on_the_agents_node()
    {
        var first = Run("agentnode=node@24", "agent=pi|@earendil-works/pi-coding-agent|1.5.0|pi");
        var second = Run("agentnode=node@24", "agent=pi|@earendil-works/pi-coding-agent|1.5.0|pi");

        Assert.True(first.ExitCode == 0, first.StdErr);
        Assert.Equal(first.StdOut, second.StdOut);
        Assert.Equal(["node@24", "npm @earendil-works/pi-coding-agent@1.5.0"], Installs());
        var lines = first.StdOut.Trim().Split('\n').Select(l => JsonNode.Parse(l)!).ToList();
        Assert.Equal(["agentnode", "agent"], lines.Select(l => l["kind"]!.GetValue<string>()));
        Assert.Equal([$"{Root}/mise/installs/node/24.0/bin"], lines[0]["path"]!.AsArray().Select(p => p!.GetValue<string>()));
        var line = lines[1];
        var wrap = Path.Combine(Root, "agents", "pi", "1.5.0", "wrap");
        Assert.Equal([wrap], line["path"]!.AsArray().Select(p => p!.GetValue<string>()));
        var wrapper = File.ReadAllText(Path.Combine(wrap, "pi"));
        Assert.Contains($"exec \"{Root}/mise/installs/node/24.0/bin/node\" \"{Root}/agents/pi/1.5.0/node_modules/pkg/cli.js\"", wrapper);
    }
    [Theory]
    [InlineData("echo 'npm error 404' >&2; exit 1", "npm error 404")]
    [InlineData("mkdir -p \"$prefix/node_modules/.bin\"; printf '#!/bin/sh\\necho broken >&2; exit 3\\n' > \"$prefix/node_modules/.bin/pi\"; chmod +x \"$prefix/node_modules/.bin/pi\"", "'pi --version' does not start (exit 3): broken")]
    public void An_agent_that_cannot_be_installed_or_started_stops_the_script_and_is_not_left_complete(string npm, string why)
    {
        WriteExecutable("npm", "#!/bin/bash\nprefix=$(printf '%s\\n' \"$@\" | grep -A1 -x -- --prefix | tail -1)\n" + npm);

        var result = Run("agentnode=node@24", "agent=pi|@earendil-works/pi-coding-agent|1.5.0|pi");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(why, result.StdErr);
        Assert.False(File.Exists(Path.Combine(Root, "agents", "pi", "1.5.0", ".ild-complete")));
    }

    [Theory]
    [InlineData("npm")]
    [InlineData("release")]
    public void An_update_or_rollback_starts_an_install_the_store_has_again_and_a_run_does_not(string kind)
    {
        string[] request;
        if (kind == "npm") request = ["agentnode=node@24", "agent=pi|@earendil-works/pi-coding-agent|1.5.0|pi"];
        else
        {
            ServeRelease(ReleaseArchive("antigravity", ManagedAgentReleaseTests.AgentScript), "1.5.16");
            request = ["release=" + Release()];
        }
        var installed = Run(request);
        Assert.True(installed.ExitCode == 0, installed.StdErr);
        var line = JsonNode.Parse(installed.StdOut.Trim().Split('\n')[^1])!;
        // What the wrapper starts: an npm agent's own wrapper is written afresh each time.
        var started = kind == "npm"
            ? Path.Combine(Root, "agents", "pi", "1.5.0", "node_modules", "pkg", "cli.js")
            : Path.Combine(line["path"]![0]!.GetValue<string>(), "agy");
        File.WriteAllText(started, "#!/bin/sh\nexit 3\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(started, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var run = Run(request);
        _environment = new Dictionary<string, string>(_environment) { ["ILD_AGENT_INSTALL"] = "exact" };
        var rollback = Run(request);

        Assert.True(run.ExitCode == 0, run.StdErr);
        Assert.NotEqual(0, rollback.ExitCode);
        Assert.Contains("--version' does not start (exit 3)", rollback.StdErr);
    }

    [Theory]
    [InlineData("update", "1.5.16", "the agy release manifest for linux_amd64 is incomplete")]
    [InlineData("exact", "1.5.16", "the agy release manifest for linux_amd64 is incomplete")]
    [InlineData("update", "1.6.0", null)]
    [InlineData("exact", "1.6.0", "agy 1.5.16 cannot be installed: the release server offers only 1.6.0")]
    public void An_update_or_rollback_does_not_settle_for_another_release(string install, string offered, string? refusal)
    {
        var archive = ReleaseArchive("antigravity", ManagedAgentReleaseTests.AgentScript);
        ServeRelease(archive, "1.5.0");
        Uname("Linux", "x86_64");
        _muslGlob = Path.Combine(_dir, "no-musl", "*musl*");
        Run("release=" + Release("1.5.0"));
        ServeRelease(archive, offered);
        // The version wanted is no longer offered, or the server cannot be read at all.
        if (offered == "1.5.16") File.WriteAllText(Path.Combine(_dir, "manifest.json"), "<html>not found</html>");
        _environment = new Dictionary<string, string>(_environment) { ["ILD_AGENT_INSTALL"] = install };

        var result = Run("release=" + Release("1.5.16"));

        if (refusal is null)
        {
            Assert.True(result.ExitCode == 0, result.StdErr);
            Assert.Equal("1.6.0", JsonNode.Parse(result.StdOut.Trim())!["version"]!.GetValue<string>());
        }
        else
        {
            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains(refusal, result.StdErr);
        }
    }

    // -- A release agent: the run host reads the manifest for its own platform --------------------------------------------

    private const string ReleaseUrl = "https://downloads.example/agy.tar.gz";

    private string ReleaseArchive(string entry, string content)
    {
        var source = Directory.CreateDirectory(Path.Combine(_dir, "release-src")).FullName;
        File.WriteAllText(Path.Combine(source, entry), content);
        var archive = Path.Combine(_dir, "release.tar.gz");
        using var tar = Process.Start(new ProcessStartInfo("tar", ["-czf", archive, "-C", source, entry]))!;
        tar.WaitForExit();
        return archive;
    }

    private string CurlLog => Path.Combine(_dir, "curl.log");

    /// <summary>A curl that answers the manifest and the archive from files, and logs each address it is asked for.</summary>
    private void ServeRelease(string archive, string version, string? sha512 = null, string url = ReleaseUrl)
    {
        var manifest = Path.Combine(_dir, "manifest.json");
        sha512 ??= Convert.ToHexStringLower(System.Security.Cryptography.SHA512.HashData(File.ReadAllBytes(archive)));
        File.WriteAllText(manifest, $$"""{"version":"{{version}}","url":"{{url}}","sha512":"{{sha512}}"}""");
        WriteExecutable("curl", """
            #!/bin/bash
            out=""; url=""
            while [ $# -gt 0 ]; do case "$1" in -o) out="$2"; shift 2 ;; -*) shift ;; *) url="$1"; shift ;; esac; done
            echo "$url" >> "$FAKE_CURL_LOG"
            case "$url" in
              */manifests/*.json) cat "$FAKE_MANIFEST" ;;
              *agy.tar.gz) cp "$FAKE_ARCHIVE" "$out" ;;
              *) exit 22 ;;
            esac
            """);
        _environment = new Dictionary<string, string>(_environment)
        {
            ["FAKE_CURL_LOG"] = CurlLog, ["FAKE_MANIFEST"] = manifest, ["FAKE_ARCHIVE"] = archive,
        };
    }

    private static string Release(string version = "1.5.16")
        => System.Text.Json.JsonSerializer.Serialize(new
        {
            key = "agy", manifest = "https://releases.example/manifests/{platform}.json", version, bin = "agy", entry = "antigravity",
        });

    private void Uname(string system, string machine)
    {
        WriteExecutable("uname", """
            #!/bin/bash
            case "$1" in -s) echo "$FAKE_SYSTEM" ;; -m) echo "$FAKE_MACHINE" ;; esac
            """);
        _environment = new Dictionary<string, string>(_environment) { ["FAKE_SYSTEM"] = system, ["FAKE_MACHINE"] = machine };
    }

    // The same table as ManagedAgentReleaseTests.Platforms_are_named_by_system_architecture_and_c_library, for the script.
    [Theory]
    [InlineData("Linux", "x86_64", false, "linux_amd64")]
    [InlineData("Linux", "aarch64", false, "linux_arm64")]
    [InlineData("Linux", "x86_64", true, "linux_amd64_musl")]
    [InlineData("Linux", "arm64", true, "linux_arm64_musl")]
    [InlineData("Darwin", "arm64", false, "darwin_arm64")]
    [InlineData("Darwin", "x86_64", true, "darwin_amd64")]
    public void A_run_host_names_its_platform_by_system_architecture_and_c_library(string system, string machine, bool musl, string expected)
    {
        ServeRelease(ReleaseArchive("antigravity", ManagedAgentReleaseTests.AgentScript), "1.5.16");
        Uname(system, machine);
        var libc = Directory.CreateDirectory(Path.Combine(_dir, "lib")).FullName;
        if (musl) File.WriteAllText(Path.Combine(libc, "ld-musl-x86_64.so.1"), "");
        _muslGlob = Path.Combine(libc, "*musl*");

        var result = Run("release=" + Release());

        Assert.True(result.ExitCode == 0, result.StdErr);
        Assert.Equal($"https://releases.example/manifests/{expected}.json", File.ReadAllLines(CurlLog)[0]);
    }

    [Theory]
    [InlineData("Linux", "riscv64")]
    [InlineData("FreeBSD", "x86_64")]
    public void A_run_host_with_no_build_for_it_says_so(string system, string machine)
    {
        ServeRelease(ReleaseArchive("antigravity", ManagedAgentReleaseTests.AgentScript), "1.5.16");
        Uname(system, machine);

        var result = Run("release=" + Release());

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("has no build for", result.StdErr);
        Assert.False(File.Exists(CurlLog));
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public void The_script_unpacks_the_same_file_and_sets_the_same_mode_as_the_install_on_ilds_own_machine()
    {
        ServeRelease(ReleaseArchive("antigravity", ManagedAgentReleaseTests.AgentScript), "1.5.16");

        var result = Run("release=" + Release());

        Assert.True(result.ExitCode == 0, result.StdErr);
        var unpacked = Directory.EnumerateFiles(Root, "antigravity", SearchOption.AllDirectories).Single();
        Assert.Equal(ManagedAgentReleaseTests.AgentScript, File.ReadAllText(unpacked));
        Assert.Equal(ILD.Core.Services.Implementations.ManagedAgentService.ExecutableMode, File.GetUnixFileMode(unpacked));
    }

    [Fact]
    public void An_install_that_is_complete_is_used_without_asking_the_release_server_again()
    {
        ServeRelease(ReleaseArchive("antigravity", ManagedAgentReleaseTests.AgentScript), "1.5.16");
        Run("release=" + Release());
        File.Delete(CurlLog);
        WriteExecutable("curl", "#!/bin/bash\necho offline >&2\nexit 7");

        var result = Run("release=" + Release());

        Assert.True(result.ExitCode == 0, result.StdErr);
        Assert.Equal("1.5.16", JsonNode.Parse(result.StdOut.Trim())!["version"]!.GetValue<string>());
        Assert.DoesNotContain("offline", result.StdErr);
    }

    [Fact]
    public void With_the_server_unreachable_the_newest_install_on_the_host_is_used_with_a_warning()
    {
        ServeRelease(ReleaseArchive("antigravity", ManagedAgentReleaseTests.AgentScript), "1.5.16");
        Run("release=" + Release("1.5.16"));
        WriteExecutable("curl", "#!/bin/bash\nexit 7");

        var result = Run("release=" + Release("1.5.20"));

        Assert.True(result.ExitCode == 0, result.StdErr);
        Assert.Equal("1.5.16", JsonNode.Parse(result.StdOut.Trim())!["version"]!.GetValue<string>());
        Assert.Contains("could not read the agy release manifest", result.StdErr);
        Assert.Contains("the installed agy 1.5.16 is used", result.StdErr);
    }

    [Fact]
    public void A_manifest_the_server_offers_the_held_version_of_is_installed_at_that_version()
    {
        ServeRelease(ReleaseArchive("antigravity", ManagedAgentReleaseTests.AgentScript), "1.5.16");

        var result = Run("release=" + Release("1.5.16"));

        Assert.DoesNotContain("no longer offered", result.StdErr);
        Assert.Equal("1.5.16", JsonNode.Parse(result.StdOut.Trim())!["version"]!.GetValue<string>());
    }

    [Fact]
    public void An_archive_without_the_executable_stops_the_script_and_leaves_the_install_incomplete()
    {
        ServeRelease(ReleaseArchive("something-else", "x"), "1.5.16");

        var result = Run("release=" + Release());

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("could not unpack antigravity", result.StdErr);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(Root, "agents"), ".ild-complete", SearchOption.AllDirectories));
    }

    [Fact]
    public void An_executable_that_is_a_link_in_the_archive_is_not_taken()
    {
        var source = Directory.CreateDirectory(Path.Combine(_dir, "link-src")).FullName;
        File.CreateSymbolicLink(Path.Combine(source, "antigravity"), "/bin/sh");
        var archive = Path.Combine(_dir, "link.tar.gz");
        using (var tar = Process.Start(new ProcessStartInfo("tar", ["-czf", archive, "-C", source, "antigravity"]))!) tar.WaitForExit();
        ServeRelease(archive, "1.5.16");

        var result = Run("release=" + Release());

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("has no regular file antigravity", result.StdErr);
    }

    [Fact]
    public void A_release_agent_is_read_from_the_manifest_of_the_run_hosts_own_platform_and_wrapped_without_the_agents_node()
    {
        ServeRelease(ReleaseArchive("antigravity", "#!/bin/sh\necho agy 1.5.16\n"), "1.5.16");

        var first = Run("release=" + Release());
        var second = Run("release=" + Release());

        Assert.True(first.ExitCode == 0, first.StdErr);
        Assert.Equal(first.StdOut, second.StdOut);
        var requested = File.ReadAllLines(CurlLog)[0];
        Assert.Matches(@"^https://releases\.example/manifests/(linux_(amd64|arm64)(_musl)?|darwin_(amd64|arm64))\.json$", requested);
        var platform = requested["https://releases.example/manifests/".Length..^".json".Length];
        var line = JsonNode.Parse(first.StdOut.Trim())!;
        Assert.Equal("agent", line["kind"]!.GetValue<string>());
        Assert.Equal("1.5.16", line["version"]!.GetValue<string>());
        var wrap = Path.Combine(Root, "agents", "agy", $"1.5.16-{platform}", "wrap");
        Assert.Equal([wrap], line["path"]!.AsArray().Select(p => p!.GetValue<string>()));
        Assert.Contains($"exec \"{Root}/agents/agy/1.5.16-{platform}/release/antigravity\"", File.ReadAllText(Path.Combine(wrap, "agy")));
        Assert.Single(File.ReadAllLines(CurlLog), url => url == ReleaseUrl);
        Assert.Empty(Installs());
    }

    [Fact]
    public void A_release_agent_whose_version_the_server_no_longer_offers_gets_the_one_it_names_and_says_so()
    {
        ServeRelease(ReleaseArchive("antigravity", "#!/bin/sh\necho 1.6.0\n"), "1.6.0");

        var result = Run("release=" + Release("1.5.16"));

        Assert.True(result.ExitCode == 0, result.StdErr);
        Assert.Equal("1.6.0", JsonNode.Parse(result.StdOut.Trim())!["version"]!.GetValue<string>());
        Assert.Contains("1.5.16 is no longer offered", result.StdErr);
    }

    [Fact]
    public void A_release_that_does_not_match_its_manifests_checksum_is_not_installed_and_says_why()
    {
        ServeRelease(ReleaseArchive("antigravity", "#!/bin/sh\necho 1.6.0\n"), "1.5.16", sha512: new string('0', 128));

        var result = Run("release=" + Release());

        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal("", result.StdOut.Trim());
        Assert.Contains("does not match its manifest's checksum", result.StdErr);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(Root, "agents", "agy"), ".ild-complete", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("../../x")]
    [InlineData("1.5.16/../../x")]
    [InlineData("1.5.16 ")]
    [InlineData("latest")]
    [InlineData("")]
    public void A_manifest_version_that_is_not_a_version_number_is_refused_before_anything_is_written(string version)
    {
        ServeRelease(ReleaseArchive("antigravity", "#!/bin/sh\necho 1.6.0\n"), version);

        var result = Run("release=" + Release());

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("release manifest", result.StdErr);
        Assert.Contains("incomplete", result.StdErr);
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(Root, "agents")));
        Assert.False(File.Exists(Path.Combine(_dir, "x")));
    }

    [Theory]
    [InlineData("../../x", ReleaseUrl, null)]
    [InlineData("1.6.0", "http://downloads.example/agy.tar.gz", null)]
    [InlineData("1.6.0", ReleaseUrl, "")]
    public void A_manifest_that_is_not_usable_falls_back_to_the_install_on_the_host_like_one_that_cannot_be_read(string version, string url, string? sha512)
    {
        var archive = ReleaseArchive("antigravity", ManagedAgentReleaseTests.AgentScript);
        ServeRelease(archive, "1.5.16");
        Run("release=" + Release("1.5.16"));
        ServeRelease(archive, version, sha512, url);

        var result = Run("release=" + Release("1.5.20"));

        Assert.True(result.ExitCode == 0, result.StdErr);
        Assert.Equal("1.5.16", JsonNode.Parse(result.StdOut.Trim())!["version"]!.GetValue<string>());
        Assert.Contains("release manifest", result.StdErr);
        Assert.Contains("is incomplete; the installed agy 1.5.16 is used", result.StdErr);
        Assert.Single(Directory.GetDirectories(Path.Combine(Root, "agents", "agy")));
        Assert.False(File.Exists(Path.Combine(_dir, "x")));
        Assert.False(File.Exists(Path.Combine(Root, "x")));
    }

    [Fact]
    public void A_manifest_that_is_not_json_falls_back_to_the_install_or_says_there_is_none()
    {
        var archive = ReleaseArchive("antigravity", ManagedAgentReleaseTests.AgentScript);
        ServeRelease(archive, "1.5.16");
        File.WriteAllText(Path.Combine(_dir, "manifest.json"), "<html>not found</html>");

        var none = Run("release=" + Release("1.5.20"));
        Assert.NotEqual(0, none.ExitCode);
        Assert.Contains("is incomplete, and no agy is installed here", none.StdErr);

        File.WriteAllText(Path.Combine(_dir, "manifest.json"), $$"""{"version":"1.5.16","url":"{{ReleaseUrl}}","sha512":"{{Convert.ToHexStringLower(System.Security.Cryptography.SHA512.HashData(File.ReadAllBytes(archive)))}}"}""");
        Run("release=" + Release("1.5.16"));
        File.WriteAllText(Path.Combine(_dir, "manifest.json"), "<html>not found</html>");

        var installed = Run("release=" + Release("1.5.20"));
        Assert.True(installed.ExitCode == 0, installed.StdErr);
        Assert.Equal("1.5.16", JsonNode.Parse(installed.StdOut.Trim())!["version"]!.GetValue<string>());
    }

    [Fact]
    public void A_manifest_that_cannot_be_read_stops_the_script_with_a_clear_message()
    {
        WriteExecutable("curl", "#!/bin/bash\nexit 22");

        var result = Run("release=" + Release());

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("could not read the agy release manifest", result.StdErr);
        Assert.Contains("no agy is installed here", result.StdErr);
    }

    [Fact]
    public void A_run_host_without_curl_says_so_instead_of_failing_on_the_first_command_that_needs_it()
    {
        var tools = Directory.CreateDirectory(Path.Combine(_dir, "tools")).FullName;
        foreach (var tool in new[] { "bash", "jq", "flock", "tar", "sha512sum", "uname", "mkdir", "rm", "chmod", "touch", "head", "tr", "readlink", "cat", "grep", "sed", "env", "dirname", "ls" })
        {
            var source = new[] { "/usr/bin/" + tool, "/bin/" + tool }.FirstOrDefault(File.Exists);
            if (source is not null) File.CreateSymbolicLink(Path.Combine(tools, tool), source);
        }

        var result = RunWithPath(tools, "release=" + Release());

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("curl is needed to install agy", result.StdErr);
    }

    private static string[] PathOf(string stdout) => JsonNode.Parse(stdout.Trim().Split('\n')[^1])!["path"]!.AsArray().Select(p => p!.GetValue<string>()).ToArray();

    [Fact]
    public void A_dotnet_sdk_from_9_0_200_gets_the_azure_artifacts_credential_provider_on_its_path_once_per_sdk()
    {
        var first = Run("tool=dotnet@10");
        var again = Run("tool=dotnet@10");
        var sameSdk = Run("tool=dotnet@10.0");

        Assert.True(first.ExitCode == 0, first.StdErr);
        var provider = $"{Root}/nuget-credprovider/{ProviderVersion}/10.0.100";
        Assert.Equal([$"{Root}/mise/installs/dotnet/10.0/bin", provider], PathOf(first.StdOut));
        Assert.True(File.Exists(Path.Combine(provider, NuGetCredentialProvider.ToolCommand)));
        Assert.Equal(first.StdOut, again.StdOut);
        Assert.Contains(provider, PathOf(sameSdk.StdOut));
        Assert.Equal(["dotnet@10", $"credprovider {ProviderVersion}", "dotnet@10.0"], Installs());
        Assert.Empty(Downloads());
    }

    private const string PinnedVersion = "2.0.5";

    [Fact]
    public void Without_an_image_package_the_provider_is_downloaded_once_and_the_next_sdk_reuses_it()
    {
        File.Delete(ProviderPackage);
        // The real dotnet keeps the package it installed from under .store, which the fake does here.
        WriteExecutable("dotnet", """
            #!/bin/bash
            [ "$1" = --version ] && { echo "${FAKE_SDK:-10.0.100}"; exit; }
            dir=$(printf '%s\n' "$@" | grep -A1 -x -- --tool-path | tail -1)
            ver=$(printf '%s\n' "$@" | grep -A1 -x -- --version | tail -1)
            src=$(printf '%s\n' "$@" | grep -A1 -x -- --source | tail -1)
            id=microsoft.artifacts.credentialprovider.nuget.tool
            mkdir -p "$dir/.store/$id/$ver/$id/$ver"
            cp "$src/$id.$ver.nupkg" "$dir/.store/$id/$ver/$id/$ver/" || exit 1
            printf '#!/bin/sh\n' > "$dir/nuget-plugin-microsoft-artifacts-credential-provider"
            chmod +x "$dir/nuget-plugin-microsoft-artifacts-credential-provider"; echo "credprovider $ver" >> "$FAKE_LOG"
            """);

        var first = Run("tool=dotnet@10");
        _sdk = "10.0.200";
        var second = Run("tool=dotnet@10.0");

        Assert.True(first.ExitCode == 0, first.StdErr);
        Assert.True(PathOf(first.StdOut).Length == 2, first.StdErr);
        Assert.Contains($"{Root}/nuget-credprovider/{PinnedVersion}/10.0.100", PathOf(first.StdOut));
        Assert.True(second.ExitCode == 0, second.StdErr);
        Assert.Contains($"{Root}/nuget-credprovider/{PinnedVersion}/10.0.200", PathOf(second.StdOut));
        Assert.Equal([$"curl https://api.nuget.org/v3-flatcontainer/microsoft.artifacts.credentialprovider.nuget.tool/{PinnedVersion}/microsoft.artifacts.credentialprovider.nuget.tool.{PinnedVersion}.nupkg"], Downloads());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_provider_that_cannot_be_downloaded_keeps_the_sdk_says_why_and_is_tried_again(bool refused)
    {
        File.Delete(ProviderPackage);
        var real = _checksum;
        if (refused) With(("FAKE_CURL_FAIL", "1"));
        else _checksum = new string('0', 64);

        var without = Run("tool=dotnet@10");

        Assert.True(without.ExitCode == 0, without.StdErr);
        Assert.Equal([$"{Root}/mise/installs/dotnet/10.0/bin"], PathOf(without.StdOut));
        Assert.True(RunToolStore.LacksCredentialProvider(without.StdOut));
        var note = Assert.Single(without.StdErr.Split('\n'), l => l.StartsWith("ild: ", StringComparison.Ordinal));
        Assert.Contains(refused ? "response 403" : "does not match the checksum", note);
        Assert.Contains("api.nuget.org in the Installers scope", note);
        Assert.Equal(["dotnet@10"], Installs());

        With(("FAKE_CURL_FAIL", ""));
        _checksum = real;
        var with = Run("tool=dotnet@10");

        Assert.Contains($"{Root}/nuget-credprovider/{PinnedVersion}/10.0.100", PathOf(with.StdOut));
        Assert.False(RunToolStore.LacksCredentialProvider(with.StdOut));
    }

    [Fact]
    public void A_provider_version_that_cannot_be_downloaded_leaves_the_one_the_sdk_has_and_says_so()
    {
        Run("tool=dotnet@10");
        File.Delete(ProviderPackage);
        With(("FAKE_CURL_FAIL", "1"));

        var result = Run("tool=dotnet@10");

        Assert.True(result.ExitCode == 0, result.StdErr);
        Assert.Contains($"{Root}/nuget-credprovider/{ProviderVersion}/10.0.100", PathOf(result.StdOut));
        var note = Assert.Single(result.StdErr.Split('\n'), l => l.StartsWith("ild: ", StringComparison.Ordinal));
        Assert.Contains("keeps the Azure Artifacts credential provider it has", note);
        Assert.DoesNotContain("401 (", note);
    }

    [Fact]
    public void A_listed_dotnet_sdk_without_the_provider_is_installed_again_only_once_it_can_be_had()
    {
        File.Delete(ProviderPackage);
        With(("ILD_TOOL_INSTALLED", "1"), ("ILD_TOOL_INSTALLED_VERSION", "10.0"), ("ILD_TOOL_LACKS_PROVIDER", "1"), ("FAKE_CURL_FAIL", "1"));

        var refused = Run("usertool", "mise", "dotnet@10");
        With(("FAKE_CURL_FAIL", ""));
        var allowed = Run("usertool", "mise", "dotnet@10");

        // Nothing is printed, so the installed SDK stays in use.
        Assert.True(refused.ExitCode == RunToolStore.NothingNewer, refused.StdErr);
        Assert.Equal("", refused.StdOut.Trim());
        Assert.True(allowed.ExitCode == 0, allowed.StdErr);
        Assert.Contains($"{Root}/nuget-credprovider/{PinnedVersion}/10.0.100", PathOf(allowed.StdOut));
    }

    [Fact]
    public void An_sdk_older_than_9_0_200_gets_no_provider_and_says_why()
    {
        _sdk = "8.0.404";
        var result = Run("tool=dotnet@8");

        Assert.True(result.ExitCode == 0, result.StdErr);
        Assert.Equal([$"{Root}/mise/installs/dotnet/8.0/bin"], PathOf(result.StdOut));
        Assert.Contains("only from SDK 9.0.200", result.StdErr);
        Assert.Equal(["dotnet@8"], Installs());
        Assert.Equal(result.StdOut, Run("tool=dotnet@8").StdOut);
        Assert.Equal(["dotnet@8"], Installs());
    }

    [Fact]
    public void A_dotnet_manifest_from_before_the_provider_gets_it_without_installing_dotnet_again()
    {
        Run("tool=dotnet@10");
        var manifest = Path.Combine(Root, "manifests", "dotnet@10.json");
        var old = JsonNode.Parse(File.ReadAllText(manifest))!.AsObject();
        old.Remove("nuget");
        old["path"] = new JsonArray(old["path"]!.AsArray()[0]!.GetValue<string>());
        File.WriteAllText(manifest, old.ToJsonString());

        var result = Run("tool=dotnet@10");

        Assert.True(result.ExitCode == 0, result.StdErr);
        Assert.Contains($"{Root}/nuget-credprovider/{ProviderVersion}/10.0.100", PathOf(result.StdOut));
        Assert.Equal(["dotnet@10", $"credprovider {ProviderVersion}"], Installs());
    }

    private string FeedPackage(string version) => Path.Combine(Feed, $"microsoft.artifacts.credentialprovider.nuget.tool.{version}.nupkg");

    [Fact]
    public void An_image_with_two_provider_packages_fails_the_install_and_names_them()
    {
        File.WriteAllText(FeedPackage("2.0.10"), "");
        var result = Run("tool=dotnet@10");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("ambiguous", result.StdErr);
        Assert.Contains(Feed, result.StdErr);
        Assert.Contains($"tool.{ProviderVersion}.nupkg", result.StdErr);
        Assert.Contains("tool.2.0.10.nupkg", result.StdErr);
    }

    [Fact]
    public void A_newer_provider_in_the_image_replaces_the_old_one_on_a_toolchain_already_installed()
    {
        Run("tool=dotnet@10");
        File.Delete(ProviderPackage);
        File.WriteAllText(FeedPackage("8.8.8"), "");

        var result = Run("tool=dotnet@10");

        Assert.True(result.ExitCode == 0, result.StdErr);
        Assert.Equal([$"{Root}/mise/installs/dotnet/10.0/bin", $"{Root}/nuget-credprovider/8.8.8/10.0.100"], PathOf(result.StdOut));
        Assert.Equal(["dotnet@10", $"credprovider {ProviderVersion}", "credprovider 8.8.8"], Installs());
        Assert.Equal(result.StdOut, Run("tool=dotnet@10").StdOut);
        Assert.Equal(3, Installs().Length);
    }

    [Fact]
    public void A_manifest_that_records_no_provider_version_is_upgraded_and_one_that_matches_is_left_alone()
    {
        Run("tool=dotnet@10");
        var manifest = Path.Combine(Root, "manifests", "dotnet@10.json");
        var recorded = JsonNode.Parse(File.ReadAllText(manifest))!.AsObject();
        Assert.Equal(ProviderVersion, recorded["credprovider"]!.GetValue<string>());
        recorded.Remove("credprovider");
        File.WriteAllText(manifest, recorded.ToJsonString());

        var upgraded = Run("tool=dotnet@10");

        Assert.True(upgraded.ExitCode == 0, upgraded.StdErr);
        Assert.Equal(ProviderVersion, JsonNode.Parse(File.ReadAllText(manifest))!["credprovider"]!.GetValue<string>());
        Assert.Equal([$"{Root}/mise/installs/dotnet/10.0/bin", $"{Root}/nuget-credprovider/{ProviderVersion}/10.0.100"], PathOf(upgraded.StdOut));
        Assert.Equal(["dotnet@10", $"credprovider {ProviderVersion}"], Installs());
    }

    // -- Refreshing loose specs ---------------------------------------------------------------------------------------------

    private string[] Asked() => File.Exists(LatestLog) ? File.ReadAllLines(LatestLog) : [];

    private void With(params (string Name, string Value)[] variables)
        => _environment = variables.Aggregate(_environment.ToDictionary(e => e.Key, e => e.Value), (all, v) => { all[v.Name] = v.Value; return all; });

    private static string VersionOf(string stdout) => JsonNode.Parse(stdout.Trim().Split('\n')[^1])!["version"]!.GetValue<string>();

    [Fact]
    public void A_loose_spec_past_its_interval_moves_to_the_newest_version_beside_the_old_one()
    {
        Run("tool=node@24");
        With(("ILD_TOOLS_REFRESH_SECONDS", "0"), ("FAKE_LATEST", "24.5"));

        var result = Run("tool=node@24");

        Assert.True(result.ExitCode == 0, result.StdErr);
        Assert.Equal("24.5.0", VersionOf(result.StdOut));
        Assert.Equal(["node@24", "node@24.5"], Installs());
        Assert.True(Directory.Exists(Path.Combine(Root, "mise", "installs", "node", "24.0")), "the old version stays for the runs that hold it");
        var lines = result.StdOut.Trim().Split('\n').Select(l => JsonNode.Parse(l)!).ToList();
        Assert.Equal("refreshed", lines[0]["kind"]!.GetValue<string>());
        Assert.Equal("24.0", lines[0]["from"]!.GetValue<string>());
        Assert.Equal("24.5.0", lines[0]["to"]!.GetValue<string>());
        Assert.Equal([$"{Root}/mise/installs/node/24.5.0/bin"], lines[1]["path"]!.AsArray().Select(p => p!.GetValue<string>()));
        Assert.Equal($"{Root}/mise/installs/node/24.5.0", lines[1]["env"]!["FOO_HOME"]!.GetValue<string>());
    }

    [Fact]
    public void A_spec_is_asked_again_only_once_per_interval()
    {
        With(("ILD_TOOLS_REFRESH_SECONDS", "86400"));
        Run("tool=node@24");
        Run("tool=node@24");
        Run("tool=node@24");

        Assert.Empty(Asked());
    }

    [Fact]
    public void Nothing_is_refreshed_without_an_interval()
    {
        Run("tool=node@24");
        With(("FAKE_LATEST", "24.5"));

        Assert.Equal("24.0", VersionOf(Run("tool=node@24").StdOut));
        Assert.Empty(Asked());
    }

    [Theory]
    [InlineData("node@20.1.0")]
    [InlineData("dotnet@10.0.100")]
    public void An_exact_spec_is_never_moved_or_asked_about(string spec)
    {
        Run($"tool={spec}");
        With(("ILD_TOOLS_REFRESH_SECONDS", "0"), ("FAKE_LATEST", "99.9"));

        var result = Run($"tool={spec}");

        Assert.True(result.ExitCode == 0, result.StdErr);
        Assert.Equal($"{spec.Split('@')[1]}.0", VersionOf(result.StdOut));
        Assert.Empty(Asked());
    }

    [Fact]
    public void A_check_that_cannot_be_made_keeps_the_version_with_a_warning_and_is_not_repeated_until_the_interval_is_up()
    {
        Run("tool=node@24");
        With(("ILD_TOOLS_REFRESH_SECONDS", "0"), ("FAKE_LATEST_FAIL", "1"));

        var failed = Run("tool=node@24");

        Assert.Equal(0, failed.ExitCode);
        Assert.Equal("24.0", VersionOf(failed.StdOut));
        Assert.Contains("ild: could not check what node@24 resolves to now; keeping 24.0", failed.StdErr);
        Assert.Equal(["node@24"], Installs());

        With(("ILD_TOOLS_REFRESH_SECONDS", "86400"));
        Run("tool=node@24");
        Assert.Single(Asked());
    }

    [Fact]
    public void A_newer_version_that_cannot_be_installed_keeps_the_old_one_with_a_warning()
    {
        Run("tool=node@24");
        With(("ILD_TOOLS_REFRESH_SECONDS", "0"), ("FAKE_LATEST", "99"));

        var result = Run("tool=node@24");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("24.0", VersionOf(result.StdOut));
        Assert.Contains("ild: could not install 99 for node@24; keeping 24.0", result.StdErr);
        Assert.False(File.Exists(Path.Combine(Root, "manifests", "node@24.json.tmp")));
    }

    [Fact]
    public void A_newest_version_that_is_not_newer_leaves_the_manifest_alone()
    {
        Run("tool=node@24");
        With(("ILD_TOOLS_REFRESH_SECONDS", "0"), ("FAKE_LATEST", "23.9"));

        var result = Run("tool=node@24");

        Assert.Equal("24.0", VersionOf(result.StdOut));
        Assert.Equal(["node@24"], Installs());
    }

    [Fact]
    public void A_refreshed_dotnet_sdk_has_the_credential_provider_on_its_path()
    {
        Run("tool=dotnet@10.0");
        With(("ILD_TOOLS_REFRESH_SECONDS", "0"), ("FAKE_LATEST", "10.0.5"));

        var result = Run("tool=dotnet@10.0");

        Assert.True(result.ExitCode == 0, result.StdErr);
        Assert.Equal([$"{Root}/mise/installs/dotnet/10.0.5.0/bin", $"{Root}/nuget-credprovider/{ProviderVersion}/10.0.100"], PathOf(result.StdOut.Trim().Split('\n')[^1]));
    }

    [Fact]
    public void The_agents_node_is_refreshed_like_any_loose_spec()
    {
        Run("agentnode=node@24");
        With(("ILD_TOOLS_REFRESH_SECONDS", "0"), ("FAKE_LATEST", "24.5"));

        var result = Run("agentnode=node@24", "agent=pi|@earendil-works/pi-coding-agent|1.5.0|pi");

        Assert.True(result.ExitCode == 0, result.StdErr);
        var lines = result.StdOut.Trim().Split('\n').Select(l => JsonNode.Parse(l)!).ToList();
        Assert.Equal(["refreshed", "agentnode", "agent"], lines.Select(l => l["kind"]!.GetValue<string>()));
        Assert.Contains($"exec \"{Root}/mise/installs/node/24.5.0/bin/node\"", File.ReadAllText(Path.Combine(Root, "agents", "pi", "1.5.0", "wrap", "pi")));
    }

    // -- Pruning ----------------------------------------------------------------------------------------------------------

    private string Installs(string tool, string version) => Path.Combine(Root, "mise", "installs", tool, version);

    private static void Age(string path, TimeSpan by)
    {
        var then = DateTime.UtcNow - by;
        if (Directory.Exists(path)) Directory.SetLastWriteTimeUtc(path, then); else File.SetLastWriteTimeUtc(path, then);
    }

    private string Stamp(string name) => Path.Combine(Root, "used", name);

    // node@24 refreshed to 24.5.0: 24.0 is superseded, and as old as an install from long ago.
    private void SupersedeNode()
    {
        Run("tool=node@24");
        With(("ILD_TOOLS_REFRESH_SECONDS", "0"), ("FAKE_LATEST", "24.5"));
        Run("tool=node@24");
        _environment = new Dictionary<string, string>();
        Age(Installs("node", "24.0"), TimeSpan.FromDays(3));
    }

    private static string[] Removed(string stdout)
        => [.. stdout.Trim().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!).Where(l => l["kind"]!.GetValue<string>() == "removed").Select(l => l["path"]!.GetValue<string>())];

    private static (IReadOnlyList<RunToolStore.Listed> Stores, bool Complete) Held((int ExitCode, string StdOut, string StdErr) result)
    {
        Assert.True(result.ExitCode == 0, result.StdErr);
        return RunToolStore.ParseHeld(result.StdOut);
    }

    [Fact]
    public void An_install_lists_the_store_measuring_what_it_installed_or_has_no_size_and_a_prune_measures_everything()
    {
        With(("ILD_TOOLS_HELD", "1"));
        var first = Held(Run("tool=node@24"));
        var node = Assert.Single(Assert.Single(first.Stores).Items);
        Assert.True(first.Complete);
        Assert.Equal(("tool", "node", "24.0", true, true), (node.Type, node.Name, node.Version, node.Named, node.Asked is not null));
        Assert.NotNull(node.Bytes);
        Assert.NotNull(Assert.Single(first.Stores).OtherBytes);

        With(("ILD_TOOLS_SIZED", $"{node.Path}\n{Root}"), ("ILD_TOOLS_REFRESH_SECONDS", "0"), ("FAKE_LATEST", "24.5"));
        var refreshed = Assert.Single(Held(Run("tool=node@24")).Stores).Items.OrderBy(i => i.Version).ToList();
        Assert.Equal([("24.0", false, false), ("24.5.0", true, true)], refreshed.Select(i => (i.Version, i.Named, i.Bytes is not null)));

        With(("ILD_TOOLS_REFRESH_SECONDS", ""), ("ILD_TOOLS_SIZED", Installs("node", "24.5.0")));
        var unsized = Assert.Single(Held(Run("tool=node@24")).Stores);
        Assert.Equal([("24.0", true), ("24.5.0", false)], unsized.Items.OrderBy(i => i.Version).Select(i => (i.Version, i.Bytes is not null)));
        Assert.NotNull(unsized.OtherBytes);

        File.WriteAllText(Path.Combine(Installs("node", "24.0"), "bin", "node"), new string('x', 5000));
        var pruned = Assert.Single(Held(Run("prune", "unused-days=30")).Stores);
        Assert.All(pruned.Items, i => Assert.NotNull(i.Bytes));
        Assert.NotNull(pruned.OtherBytes);
        Assert.True(pruned.Items.Single(i => i.Version == "24.0").Bytes >= 5000);
    }

    [Fact]
    public void Nothing_reached_through_a_link_is_measured()
    {
        var outside = Path.Combine(_dir, "outside", "y");
        Directory.CreateDirectory(outside);
        var installs = Path.Combine(Root, "mise", "installs");
        Directory.CreateDirectory(installs);
        Directory.CreateSymbolicLink(Path.Combine(installs, "x"), Path.GetDirectoryName(outside)!);
        Directory.CreateDirectory(Path.Combine(Root, "manifests"));
        File.WriteAllText(Path.Combine(Root, "manifests", "x.json"), $$"""{"spec":"x@1","version":"1","path":["{{installs}}/x/y"]}""");
        With(("ILD_TOOLS_HELD", "1"));

        var item = Assert.Single(Assert.Single(Held(Run("prune", "unused-days=30")).Stores).Items);

        Assert.Equal(("x", (long?)null), (item.Name, item.Bytes));
    }

    [Fact]
    public void Sizes_there_is_no_time_left_for_are_left_out_of_a_list_that_still_gets_out()
    {
        With(("ILD_TOOLS_HELD", "1"), ("ILD_TOOLS_HELD_SIZE_SECONDS", "0"));

        var held = Held(Run("tool=node@24"));

        Assert.True(held.Complete);
        Assert.Null(Assert.Single(Assert.Single(held.Stores).Items).Bytes);
    }

    [Fact]
    public void A_listing_that_fails_leaves_the_install_as_it_ended()
    {
        With(("ILD_TOOLS_HELD", "1"), ("ILD_TOOLS_HELD_SECONDS", "not-a-time"));

        var result = Run("tool=node@24");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("what the store holds could not be listed", result.StdErr);
        Assert.False(RunToolStore.ParseHeld(result.StdOut).Complete);
    }

    [Fact]
    public void Pruning_every_zone_lists_listed_tools_and_other_ILDs_zones_but_not_the_live_ones()
    {
        var claim = Path.Combine(_dir, "claim");
        string live = Guid.NewGuid().ToString("N"), other = Guid.NewGuid().ToString("N"), tool = Guid.NewGuid().ToString("N");
        foreach (var zone in new[] { live, other })
            Directory.CreateDirectory(Path.Combine(claim, zone, "aaaa", "mise", "installs", "npm-prettier", "3.0.0"));
        Directory.CreateDirectory(Path.Combine(claim, tool, "current"));
        With(("ILD_TOOLS_ROOT", claim), ("ILD_TOOLS_HELD", "1"));

        var held = Held(Run("prune", "zones", "unused-days=30", $"live={live}"));

        Assert.Equal(
            new[] { (Path.Combine(claim, other, "aaaa"), "tool"), (Path.Combine(claim, tool), "usertool") }.Order(),
            held.Stores.Select(s => (s.Dir, Assert.Single(s.Items).Type)).Order());
    }

    // Two sets of specs in one zone, the second's folder named with a line break, each with an install and a cache.
    private string[] ZoneWithALineBreakInAFolderName(string zone)
    {
        string[] folders = [Path.Combine(zone, "aaaa"), Path.Combine(zone, "bb\nbb")];
        foreach (var folder in folders)
        {
            foreach (var sub in new[] { Path.Combine("mise", "installs", "node", "20"), Path.Combine("cache", "mise") })
            {
                Directory.CreateDirectory(Path.Combine(folder, sub));
                File.WriteAllText(Path.Combine(folder, sub, "file"), new string('x', 5000));
            }
        }

        return folders;
    }

    [Fact]
    public void A_line_break_in_a_folder_name_leaves_the_list_complete_with_every_size()
    {
        var claim = Path.Combine(_dir, "claim");
        var folders = ZoneWithALineBreakInAFolderName(Path.Combine(claim, Guid.NewGuid().ToString("N")));
        With(("ILD_TOOLS_ROOT", claim), ("ILD_TOOLS_HELD", "1"));

        var held = Held(Run("prune", "zones", "unused-days=30"));

        Assert.True(held.Complete);
        Assert.Equal(folders.Order(), held.Stores.Select(s => s.Dir).Order());
        Assert.All(held.Stores, s => Assert.True(Assert.Single(s.Items).Bytes >= 5000 && s.OtherBytes >= 5000));
    }

    [Fact]
    public void A_superseded_version_nothing_uses_is_removed_and_the_current_one_stays()
    {
        SupersedeNode();

        var result = Run("prune", "unused-days=30");

        Assert.True(result.ExitCode == 0, result.StdErr);
        Assert.Equal([Installs("node", "24.0")], Removed(result.StdOut));
        Assert.False(Directory.Exists(Installs("node", "24.0")));
        Assert.True(Directory.Exists(Installs("node", "24.5.0")));
        Assert.Equal("24.5.0", VersionOf(Run("tool=node@24").StdOut));
    }

    [Fact]
    public void A_path_an_active_run_names_is_never_removed()
    {
        SupersedeNode();
        With(("ILD_KEEP", $"/usr/bin\n{Installs("node", "24.0")}/bin"));

        var result = Run("prune", "unused-days=30");

        Assert.True(result.ExitCode == 0, result.StdErr);
        Assert.Empty(Removed(result.StdOut));
        Assert.True(Directory.Exists(Installs("node", "24.0")));

        With(("ILD_KEEP", ""));
        Assert.Equal([Installs("node", "24.0")], Removed(Run("prune", "unused-days=30").StdOut));
    }

    [Fact]
    public void A_version_superseded_within_the_life_of_ilds_cache_is_left_for_the_runs_that_still_name_it()
    {
        SupersedeNode();
        Age(Installs("node", "24.0"), TimeSpan.FromDays(1.5));

        Assert.Empty(Removed(Run("prune", "unused-days=30").StdOut));
        Assert.True(Directory.Exists(Installs("node", "24.0")));
    }

    [Fact]
    public void A_toolchain_nothing_asked_for_in_the_unused_period_goes_with_its_manifest_and_installs_again_on_demand()
    {
        Run("tool=node@20");
        Run("tool=python@3.12");
        Age(Stamp("tool-node@20"), TimeSpan.FromDays(31));
        Age(Installs("node", "20.0"), TimeSpan.FromDays(31));

        var result = Run("prune", "unused-days=30");

        Assert.True(result.ExitCode == 0, result.StdErr);
        Assert.Equal([Path.Combine(Root, "manifests", "node@20.json"), Installs("node", "20.0")], Removed(result.StdOut));
        Assert.True(File.Exists(Path.Combine(Root, "manifests", "python@3.12.json")));
        Assert.True(Directory.Exists(Installs("python", "3.12.0")));

        Assert.Equal("20.0", VersionOf(Run("tool=node@20").StdOut));
        Assert.Equal(["node@20", "python@3.12", "node@20"], Installs());
    }

    [Fact]
    public void A_store_from_before_the_stamps_starts_counting_when_it_is_first_pruned()
    {
        Run("tool=node@20");
        Directory.Delete(Path.Combine(Root, "used"), true);

        Assert.Empty(Removed(Run("prune", "unused-days=1").StdOut));
        Assert.True(File.Exists(Stamp("tool-node@20")));
    }

    [Fact]
    public void Without_an_unused_period_only_what_is_superseded_is_removed()
    {
        Run("tool=node@20");
        Age(Stamp("tool-node@20"), TimeSpan.FromDays(400));

        Assert.Empty(Removed(Run("prune", "unused-days=0").StdOut));
        Assert.True(File.Exists(Path.Combine(Root, "manifests", "node@20.json")));
    }

    [Fact]
    public void The_install_caches_are_emptied()
    {
        Run("tool=node@20");
        var cache = Path.Combine(Root, "cache", "mise");
        Directory.CreateDirectory(Path.Combine(cache, "downloads"));
        File.WriteAllText(Path.Combine(cache, "downloads", "node.tar.gz"), new string('x', 1000));
        Directory.CreateDirectory(Path.Combine(Root, "cache", "npm"));

        var result = Run("prune", "unused-days=30");

        Assert.Equal([cache], Removed(result.StdOut));
        Assert.True(JsonNode.Parse(result.StdOut.Trim())!["bytes"]!.GetValue<long>() >= 1000);
        Assert.Empty(Directory.GetFileSystemEntries(cache));
        Assert.True(Directory.Exists(Path.Combine(Root, "cache", "npm")));
    }

    [Fact]
    public void A_superseded_credential_provider_folder_is_removed_and_the_current_one_stays()
    {
        Run("tool=dotnet@10");
        File.Delete(ProviderPackage);
        File.WriteAllText(FeedPackage("8.8.8"), "");
        Run("tool=dotnet@10");
        var old = Path.Combine(Root, "nuget-credprovider", ProviderVersion, "10.0.100");
        Age(old, TimeSpan.FromDays(3));

        var result = Run("prune", "unused-days=30");

        Assert.Equal([old], Removed(result.StdOut));
        Assert.False(Directory.Exists(Path.Combine(Root, "nuget-credprovider", ProviderVersion)));
        Assert.True(Directory.Exists(Path.Combine(Root, "nuget-credprovider", "8.8.8", "10.0.100")));
    }

    [Fact]
    public void An_agent_version_no_one_has_asked_for_lately_is_removed_unless_a_run_has_it()
    {
        Run("agentnode=node@24", "agent=pi|@earendil-works/pi-coding-agent|1.4.0|pi");
        Run("agentnode=node@24", "agent=pi|@earendil-works/pi-coding-agent|1.5.0|pi");
        var old = Path.Combine(Root, "agents", "pi", "1.4.0");
        Age(Stamp("agent-pi-1.4.0"), TimeSpan.FromDays(2.5));
        With(("ILD_KEEP", $"{old}/wrap"));

        Assert.Empty(Removed(Run("prune", "unused-days=30").StdOut));

        With(("ILD_KEEP", ""));
        Assert.Equal([old], Removed(Run("prune", "unused-days=30").StdOut));
        Assert.True(Directory.Exists(Path.Combine(Root, "agents", "pi", "1.5.0")));
    }

    [Fact]
    public void The_version_a_rollback_returns_to_is_not_pruned_however_long_ago_it_was_installed()
    {
        Run("agentnode=node@24", "agent=pi|@earendil-works/pi-coding-agent|1.4.0|pi");
        Run("agentnode=node@24", "agent=pi|@earendil-works/pi-coding-agent|1.5.0|pi");
        ServeRelease(ReleaseArchive("antigravity", ManagedAgentReleaseTests.AgentScript), "1.5.16");
        Run("release=" + Release());
        var stamps = Directory.GetFiles(Path.Combine(Root, "used"), "agent-*");
        foreach (var stamp in stamps) Age(stamp, TimeSpan.FromDays(40));

        var removed = Removed(Run(["prune", "unused-days=30", .. RunToolStore.KeptArguments([("pi", "1.4.0"), ("agy", "1.5.16")])]).StdOut);

        Assert.Equal([Path.Combine(Root, "agents", "pi", "1.5.0")], removed);
    }

    [Fact]
    public void A_retired_install_whose_folder_was_left_read_only_is_still_removed()
    {
        var install = Guid.NewGuid().ToString("N");
        var zone = Path.Combine(Root, install);
        var current = Directory.CreateDirectory(Path.Combine(zone, "current")).FullName;
        File.WriteAllText(Path.Combine(current, "program"), "x");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(current, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        var result = Run("prune", "zones", "unused-days=0", $"gone={install}");

        Assert.True(result.ExitCode == 0, result.StdErr);
        Assert.False(Directory.Exists(zone), result.StdErr);
    }

    [Fact]
    public void A_prune_gives_up_a_store_an_install_is_holding_and_removes_nothing()
    {
        SupersedeNode();
        Assert.SkipUnless(OperatingSystem.IsLinux(), "needs Linux");
        using var holder = Process.Start(new ProcessStartInfo("bash", ["-c", $"exec 7>'{Root}/.store.lock'; flock -s 7; echo held; sleep 30"]) { RedirectStandardOutput = true })!;
        try
        {
            Assert.Equal("held", holder.StandardOutput.ReadLine());
            With(("ILD_PRUNE_LOCK_SECONDS", "0.1"));

            var result = Run("prune", "unused-days=30");

            Assert.Equal(0, result.ExitCode);
            Assert.Contains("is being installed into", result.StdErr);
            Assert.Empty(Removed(result.StdOut));
            Assert.True(Directory.Exists(Installs("node", "24.0")));
        }
        finally
        {
            holder.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public void An_install_waits_for_a_prune_that_holds_the_store()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && Has("flock"), "needs Linux with flock");
        Directory.CreateDirectory(Root);
        using var holder = HoldUntilRefused(Path.Combine(Root, ".store.lock"), "-x");
        try
        {
            var result = Run("tool=node@20");

            Assert.True(File.Exists(Waited), "the install went ahead while a prune held the store");
            Assert.Equal(0, result.ExitCode);
            holder.WaitForExit();
        }
        finally { holder.Kill(entireProcessTree: true); }
    }

    // A repository's zone is mounted at one path, with a folder per set of specs, each a store of its own.
    [Fact]
    public void A_spec_set_folder_of_a_repository_nothing_asked_for_in_the_unused_period_is_removed_whole()
    {
        var zone = Path.Combine(_dir, "repo-zone");
        string Folder(string name) => Path.Combine(zone, name);
        foreach (var name in new[] { "aaaa", "bbbb", "cccc" })
        {
            Directory.CreateDirectory(Path.Combine(Folder(name), "used"));
            File.WriteAllText(Path.Combine(Folder(name), "used", "tool-node@20"), "");
        }
        Age(Path.Combine(Folder("aaaa"), "used", "tool-node@20"), TimeSpan.FromDays(40));
        Age(Path.Combine(Folder("bbbb"), "used", "tool-node@20"), TimeSpan.FromDays(40));
        With(("ILD_TOOLS_ROOT", zone), ("ILD_KEEP", $"{Folder("bbbb")}/mise/installs/node/20.0/bin"));

        var result = Run("prune", "folders", "unused-days=30");

        Assert.True(result.ExitCode == 0, result.StdErr);
        Assert.Equal([Folder("aaaa")], Removed(result.StdOut));
        Assert.True(Directory.Exists(Folder("bbbb")), "an active run names it");
        Assert.True(Directory.Exists(Folder("cccc")));
    }

    [Fact]
    public void The_zone_of_a_repository_ILD_no_longer_has_is_emptied_once_idle_and_reported()
    {
        var zone = Path.Combine(_dir, "orphan-zone");
        Directory.CreateDirectory(Path.Combine(zone, "abcd", "used"));
        var stamp = Path.Combine(zone, "abcd", "used", "tool-node@20");
        File.WriteAllText(stamp, "");
        With(("ILD_TOOLS_ROOT", zone));

        Assert.Equal("", Run("prune", "orphan", "unused-days=30").StdOut.Trim());
        Age(stamp, TimeSpan.FromDays(2));
        Assert.Equal("", Run("prune", "orphan", "unused-days=30").StdOut.Trim());
        Age(stamp, TimeSpan.FromDays(40));

        var result = Run("prune", "orphan", "unused-days=30");

        Assert.Contains("\"kind\":\"zone\"", result.StdOut);
        Assert.Empty(Directory.GetFileSystemEntries(zone));
    }

    [Fact]
    public void Repositories_zones_on_one_claim_lose_those_ILD_no_longer_has_and_keep_live_ones()
    {
        var claim = Path.Combine(_dir, "claim");
        var live = Guid.NewGuid().ToString("N");
        var gone = Guid.NewGuid().ToString("N");
        foreach (var id in new[] { live, gone })
        {
            Directory.CreateDirectory(Path.Combine(claim, id, "aaaa", "used"));
            var stamp = Path.Combine(claim, id, "aaaa", "used", "tool-node@20");
            File.WriteAllText(stamp, "");
            Age(stamp, TimeSpan.FromDays(40));
        }
        With(("ILD_TOOLS_ROOT", claim));

        var replaced = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(Path.Combine(claim, replaced, "current"));
        // With pruning off, only what ILD let go is removed, however fresh.
        Assert.Contains(Path.Combine(claim, replaced), Removed(Run("prune", "zones", "unused-days=0", $"gone={replaced}").StdOut));
        Assert.False(Directory.Exists(Path.Combine(claim, replaced)));
        Assert.True(Directory.Exists(Path.Combine(claim, gone)));

        var result = Run("prune", "zones", "unused-days=30", $"live={live}");

        Assert.True(result.ExitCode == 0, result.StdErr);
        Assert.Equal([Path.Combine(claim, gone, "aaaa"), Path.Combine(claim, gone)], Removed(result.StdOut));
        Assert.True(Directory.Exists(Path.Combine(claim, live)));
        Assert.Contains($"\"id\":\"{live}\"", result.StdOut);
        Assert.True(Directory.Exists(Path.Combine(claim, live, "aaaa")), "a live zone is only listed here; it is pruned through a mount of its own");
    }

    [Fact]
    public void An_agent_already_installed_is_wrapped_again_when_the_agents_node_moves_so_the_old_node_can_be_pruned()
    {
        Run("agentnode=node@24", "agent=pi|@earendil-works/pi-coding-agent|1.5.0|pi");
        With(("ILD_TOOLS_REFRESH_SECONDS", "0"), ("FAKE_LATEST", "24.5"));

        Run("agentnode=node@24", "agent=pi|@earendil-works/pi-coding-agent|1.5.0|pi");
        _environment = new Dictionary<string, string>();
        Age(Installs("node", "24.0"), TimeSpan.FromDays(3));
        var pruned = Run("prune", "unused-days=30");

        Assert.Equal([Installs("node", "24.0")], Removed(pruned.StdOut));
        Assert.Contains($"{Root}/mise/installs/node/24.5.0/bin/node", File.ReadAllText(Path.Combine(Root, "agents", "pi", "1.5.0", "wrap", "pi")));
        Assert.Equal(["node@24", "npm @earendil-works/pi-coding-agent@1.5.0", "node@24.5"], Installs());
    }

    [Fact]
    public void The_node_a_kept_agents_wrapper_names_is_kept_though_the_agents_node_has_moved()
    {
        Run("agentnode=node@24", "agent=pi|@earendil-works/pi-coding-agent|1.5.0|pi");
        SupersedeNode();
        With(("ILD_KEEP", Path.Combine(Root, "agents", "pi", "1.5.0", "wrap")));

        Assert.Empty(Removed(Run("prune", "unused-days=30").StdOut));

        With(("ILD_KEEP", ""));
        Assert.Equal([Installs("node", "24.0")], Removed(Run("prune", "unused-days=30").StdOut));
    }

    // A repository's zone as an installer for it mounts it: the folder of a set of specs is the store, named by its hash.
    private string RepositoryZone(string folder)
    {
        var zone = Path.Combine(_dir, "repo-zone-live");
        With(("ILD_TOOLS_ROOT", Path.Combine(zone, folder)), ("MISE_DATA_DIR", Path.Combine(zone, folder, "mise")));
        return zone;
    }

    [Fact]
    public void What_a_live_repositorys_manifest_names_survives_a_prune_of_its_zone_however_old()
    {
        var zone = RepositoryZone("aaaa");
        Run("tool=node@20.1.0");
        var install = Path.Combine(zone, "aaaa", "mise", "installs", "node", "20.1.0.0");
        Age(install, TimeSpan.FromDays(60));
        With(("ILD_TOOLS_ROOT", zone));

        var result = Run("prune", "folders", "unused-days=30");

        Assert.True(result.ExitCode == 0, result.StdErr);
        Assert.Empty(Removed(result.StdOut));
        Assert.True(Directory.Exists(install));
        Assert.True(File.Exists(Path.Combine(zone, "aaaa", "manifests", "node@20.1.0.json")));
    }

    [Fact]
    public void A_line_break_in_a_folder_name_does_not_stop_a_zones_clean_up()
    {
        var zone = Path.Combine(_dir, "zone");
        var folders = ZoneWithALineBreakInAFolderName(zone);
        var superseded = Path.Combine(folders[0], "mise", "installs", "go\n", "1");
        Directory.CreateDirectory(superseded);
        Age(superseded, TimeSpan.FromDays(10));
        With(("ILD_TOOLS_ROOT", zone));

        var result = Run("prune", "folders", "unused-days=30");

        Assert.True(result.ExitCode == 0, result.StdErr);
        Assert.Equal(folders.Select(f => Path.Combine(f, "cache", "mise")).Append(superseded).Order(), Removed(result.StdOut).Order());
    }

    [Fact]
    public void A_link_in_a_zone_is_never_followed_into_another_repositorys_folders()
    {
        var zone = Path.Combine(_dir, "linked");
        var elsewhere = Path.Combine(_dir, "elsewhere");
        Directory.CreateDirectory(Path.Combine(elsewhere, "used"));
        var stamp = Path.Combine(elsewhere, "used", "tool-node@20");
        File.WriteAllText(stamp, "");
        Age(stamp, TimeSpan.FromDays(60));
        Directory.CreateDirectory(zone);
        Directory.CreateSymbolicLink(Path.Combine(zone, "linked"), elsewhere);
        With(("ILD_TOOLS_ROOT", zone));

        Assert.Empty(Removed(Run("prune", "folders", "unused-days=30").StdOut));
        Assert.Empty(Removed(Run("prune", "zones", "unused-days=30").StdOut));
        Assert.True(Directory.Exists(elsewhere));
        Assert.True(File.Exists(stamp));
    }

    [Fact]
    public void A_manifest_that_cannot_be_read_stops_the_prune_of_that_store_with_a_warning_and_removes_nothing()
    {
        SupersedeNode();
        File.WriteAllText(Path.Combine(Root, "manifests", "broken.json"), "{ not json");

        var result = Run("prune", "unused-days=30");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("ild: ", result.StdErr);
        Assert.Contains("cannot be read", result.StdErr);
        Assert.Empty(Removed(result.StdOut));
        Assert.True(Directory.Exists(Installs("node", "24.0")));
    }

    [Theory]
    [InlineData("store")]
    [InlineData("folders")]
    [InlineData("zones")]
    [InlineData("orphan")]
    public void A_prune_makes_no_folders_of_its_own_in_the_zone(string mode)
    {
        var zone = Path.Combine(_dir, "empty-zone");
        Directory.CreateDirectory(zone);
        With(("ILD_TOOLS_ROOT", zone));

        var result = mode == "store" ? Run("prune", "unused-days=30") : Run("prune", mode, "unused-days=30");

        Assert.True(result.ExitCode == 0, result.StdErr);
        Assert.DoesNotContain(Directory.GetFileSystemEntries(zone), e => Path.GetFileName(e) is "manifests" or "agents" or "cache");
    }

    [Fact]
    public void A_scoped_npm_spec_is_refreshed_like_any_loose_one_and_an_exact_one_is_not()
    {
        Run("tool=npm:@scope/pkg@1");
        Run("tool=npm:@scope/exact@1.2.3");
        With(("ILD_TOOLS_REFRESH_SECONDS", "0"), ("FAKE_LATEST", "1.5"));

        var result = Run("tool=npm:@scope/pkg@1", "tool=npm:@scope/exact@1.2.3");

        Assert.Equal(["npm:@scope/pkg@1"], Asked());
        Assert.Contains("\"kind\":\"refreshed\"", result.StdOut);
    }

    private static Process Hold(string lockFile, string mode, string then)
    {
        var holder = Process.Start(new ProcessStartInfo("bash", ["-c", $"exec 7>'{lockFile}'; flock {mode} 7; echo held; {then}"]) { RedirectStandardOutput = true })!;
        Assert.Equal("held", holder.StandardOutput.ReadLine());
        return holder;
    }

    private string Refused => Path.Combine(_dir, "refused");
    private string Waited => Path.Combine(_dir, "waited");

    // Holds the lock until the script has been refused it. A flock in front of the real one marks that, and then, once the
    // script's own call has got the lock after all, that it waited.
    private Process HoldUntilRefused(string lockFile, string mode, string then = "")
    {
        WriteExecutable("flock", """
            #!/bin/bash
            PATH=${PATH#*:}
            flock -n "$@" && exit 0
            : > "$FAKE_REFUSED"
            flock "$@" && : > "$FAKE_WAITED"
            """);
        With(("FAKE_REFUSED", Refused), ("FAKE_WAITED", Waited));
        return Hold(lockFile, mode, $"until [ -e '{Refused}' ]; do sleep 0.02; done; {then}");
    }

    [Fact]
    public void An_install_waiting_on_a_folder_that_is_removed_under_it_makes_a_fresh_one()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && Has("flock"), "needs Linux with flock");
        var folder = Path.Combine(_dir, "zone", "aaaa");
        Directory.CreateDirectory(folder);
        With(("ILD_TOOLS_ROOT", folder), ("MISE_DATA_DIR", Path.Combine(folder, "mise")));
        using var holder = HoldUntilRefused(Path.Combine(folder, ".store.lock"), "-x", $"mv '{folder}' '{folder}.gone'; rm -rf '{folder}.gone'");
        try
        {
            var result = Run("tool=node@20");

            Assert.True(File.Exists(Waited), "the install went ahead while the folder was held");
            holder.WaitForExit();
            Assert.True(result.ExitCode == 0, result.StdErr);
            Assert.True(File.Exists(Path.Combine(folder, "manifests", "node@20.json")));
            Assert.True(File.Exists(Path.Combine(folder, ".store.lock")));
        }
        finally { holder.Kill(entireProcessTree: true); }
    }

    [Fact]
    public void A_folder_an_install_stamps_while_the_prune_waits_for_it_is_not_removed()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && Has("flock"), "needs Linux with flock");
        var zone = Path.Combine(_dir, "stamped");
        var folder = Path.Combine(zone, "aaaa");
        Directory.CreateDirectory(Path.Combine(folder, "used"));
        var stamp = Path.Combine(folder, "used", "tool-node@20");
        File.WriteAllText(stamp, "");
        Age(stamp, TimeSpan.FromDays(60));
        With(("ILD_TOOLS_ROOT", zone), ("ILD_PRUNE_LOCK_SECONDS", "120"));
        using var holder = HoldUntilRefused(Path.Combine(folder, ".store.lock"), "-s", $"touch '{stamp}'");
        try
        {
            var result = Run("prune", "folders", "unused-days=30");

            Assert.True(File.Exists(Waited), "the prune did not wait for the folder");
            holder.WaitForExit();
            Assert.True(result.ExitCode == 0, result.StdErr);
            Assert.Empty(Removed(result.StdOut));
            Assert.True(Directory.Exists(folder));
        }
        finally { holder.Kill(entireProcessTree: true); }
    }

    [Fact]
    public void A_deleted_repositorys_zone_is_emptied_folder_by_folder_under_each_folders_lock()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && Has("flock"), "needs Linux with flock");
        var zone = Path.Combine(_dir, "orphan-locked");
        foreach (var name in new[] { "aaaa", "bbbb" })
        {
            Directory.CreateDirectory(Path.Combine(zone, name, "used"));
            var stamp = Path.Combine(zone, name, "used", "tool-node@20");
            File.WriteAllText(stamp, "");
            Age(stamp, TimeSpan.FromDays(60));
        }
        With(("ILD_TOOLS_ROOT", zone), ("ILD_PRUNE_LOCK_SECONDS", "0.1"));
        using var holder = Hold(Path.Combine(zone, "bbbb", ".store.lock"), "-s", "sleep infinity");
        try
        {
            var result = Run("prune", "orphan", "unused-days=30");

            Assert.Equal([Path.Combine(zone, "aaaa")], Removed(result.StdOut));
            Assert.Contains("bbbb is being installed into", result.StdErr);
            Assert.DoesNotContain("\"kind\":\"zone\"", result.StdOut);
            Assert.True(Directory.Exists(Path.Combine(zone, "bbbb")), "an installer holds it; the volume is not deleted");
        }
        finally { holder.Kill(entireProcessTree: true); }
    }

    [Fact]
    public void An_agent_wrapped_by_several_installers_at_once_never_fails_one_of_them()
    {
        Run("agentnode=node@24", "agent=pi|@earendil-works/pi-coding-agent|1.5.0|pi");
        for (var round = 0; round < 3; round++)
        {
            var results = new (int ExitCode, string StdOut, string StdErr)[8];
            Parallel.For(0, results.Length, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
                results[i] = Run("agentnode=node@24", "agent=pi|@earendil-works/pi-coding-agent|1.5.0|pi"));
            Assert.All(results, r => Assert.True(r.ExitCode == 0, r.StdErr));
        }
    }

    [Fact]
    public void A_zone_with_no_stamps_is_left_alone_at_its_first_pass_whatever_its_folders_age()
    {
        var zone = Path.Combine(_dir, "unstamped-orphan");
        Directory.CreateDirectory(Path.Combine(zone, "abcd", "mise"));
        Age(Path.Combine(zone, "abcd"), TimeSpan.FromDays(60));
        Age(zone, TimeSpan.FromDays(60));
        With(("ILD_TOOLS_ROOT", zone));

        Assert.Equal("", Run("prune", "orphan", "unused-days=30").StdOut.Trim());
        Assert.True(Directory.Exists(Path.Combine(zone, "abcd", "mise")), "its first pass only starts its count");
        Assert.True(File.Exists(Path.Combine(zone, ".seen")));

        Age(Path.Combine(zone, ".seen"), TimeSpan.FromDays(40));
        Assert.Contains("\"kind\":\"zone\"", Run("prune", "orphan", "unused-days=30").StdOut);
        Assert.Empty(Directory.GetFileSystemEntries(zone));
    }

    [Fact]
    public void Zones_on_one_claim_with_no_stamps_are_left_alone_at_the_first_pass()
    {
        var claim = Path.Combine(_dir, "unstamped-claim");
        var other = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(Path.Combine(claim, other, "aaaa", "mise"));
        Age(Path.Combine(claim, other, "aaaa"), TimeSpan.FromDays(60));
        Age(Path.Combine(claim, other), TimeSpan.FromDays(60));
        With(("ILD_TOOLS_ROOT", claim));

        Assert.Empty(Removed(Run("prune", "zones", "unused-days=30").StdOut));
        Assert.True(Directory.Exists(Path.Combine(claim, other, "aaaa", "mise")));

        Age(Path.Combine(claim, other, ".seen"), TimeSpan.FromDays(40));
        Assert.Contains(Path.Combine(claim, other), Removed(Run("prune", "zones", "unused-days=30").StdOut));
    }

    [Fact]
    public void A_lock_file_that_is_a_link_into_another_zone_is_never_followed_or_truncated()
    {
        var victim = Path.Combine(_dir, "other-zone", "bin-tool");
        Directory.CreateDirectory(Path.GetDirectoryName(victim)!);
        File.WriteAllText(victim, "binary");
        var zone = Path.Combine(_dir, "linked-orphan");
        Directory.CreateDirectory(Path.Combine(zone, "abcd", "used"));
        var stamp = Path.Combine(zone, "abcd", "used", "tool-node@20");
        File.WriteAllText(stamp, "");
        Age(stamp, TimeSpan.FromDays(40));
        File.CreateSymbolicLink(Path.Combine(zone, "abcd", ".store.lock"), victim);
        With(("ILD_TOOLS_ROOT", zone));

        var result = Run("prune", "orphan", "unused-days=30");

        Assert.True(result.ExitCode == 0, result.StdErr);
        Assert.Equal("binary", File.ReadAllText(victim));
        Assert.Empty(Directory.GetFileSystemEntries(zone));
    }

    [Fact]
    public void A_lock_file_that_is_a_link_in_a_zone_on_one_claim_leaves_its_target_alone_and_so_does_a_store_prune_and_an_install()
    {
        var victim = Path.Combine(_dir, "claim-victim", "bin-tool");
        Directory.CreateDirectory(Path.GetDirectoryName(victim)!);
        File.WriteAllText(victim, "binary");
        var claim = Path.Combine(_dir, "linked-claim");
        var gone = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(Path.Combine(claim, gone, "aaaa", "used"));
        var stamp = Path.Combine(claim, gone, "aaaa", "used", "tool-node@20");
        File.WriteAllText(stamp, "");
        Age(stamp, TimeSpan.FromDays(40));
        File.CreateSymbolicLink(Path.Combine(claim, gone, "aaaa", ".store.lock"), victim);
        With(("ILD_TOOLS_ROOT", claim));

        Assert.True(Run("prune", "zones", "unused-days=30").ExitCode == 0);
        Assert.Equal("binary", File.ReadAllText(victim));

        // The same link in a store: pruning and installing both replace it with a lock of their own.
        With(("ILD_TOOLS_ROOT", Root));
        Directory.CreateDirectory(Root);
        File.CreateSymbolicLink(Path.Combine(Root, ".store.lock"), victim);
        Assert.True(Run("prune", "unused-days=30").ExitCode == 0);
        Assert.Equal("binary", File.ReadAllText(victim));
        File.Delete(Path.Combine(Root, ".store.lock"));
        File.CreateSymbolicLink(Path.Combine(Root, ".store.lock"), victim);
        Assert.True(Run("tool=node@20").ExitCode == 0);
        Assert.Equal("binary", File.ReadAllText(victim));
    }

    [Fact]
    public void A_seen_marker_that_is_a_link_into_another_zone_creates_nothing_there()
    {
        var other = Path.Combine(_dir, "seen-other");
        Directory.CreateDirectory(other);
        var created = Path.Combine(other, "24.9.9");
        var zone = Path.Combine(_dir, "seen-zone");
        Directory.CreateDirectory(Path.Combine(zone, "abcd"));
        File.CreateSymbolicLink(Path.Combine(zone, ".seen"), created);
        With(("ILD_TOOLS_ROOT", zone));

        var result = Run("prune", "orphan", "unused-days=30");

        Assert.True(result.ExitCode == 0, result.StdErr);
        Assert.False(File.Exists(created) || Directory.Exists(created), "a link a repository planted is not written through");
        Assert.False(new FileInfo(Path.Combine(zone, ".seen")).LinkTarget is not null);
    }

    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void A_trash_link_into_another_zone_is_removed_without_changing_what_it_leads_to()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "needs Linux");
        var victim = Path.Combine(_dir, "trash-victim", "bin");
        Directory.CreateDirectory(victim);
        var tool = Path.Combine(victim, "node");
        File.WriteAllText(tool, "x");
        File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        File.SetUnixFileMode(victim, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var zone = Path.Combine(_dir, "trash-zone");
        Directory.CreateDirectory(Path.Combine(zone, "abcd", "used"));
        File.CreateSymbolicLink(Path.Combine(zone, "abcd", ".trash-1-x"), victim);
        With(("ILD_TOOLS_ROOT", zone));
        try
        {
            var result = Run("prune", "orphan", "unused-days=30");

            Assert.True(result.ExitCode == 0, result.StdErr);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserExecute, File.GetUnixFileMode(tool));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserExecute, File.GetUnixFileMode(victim));
            Assert.False(File.Exists(Path.Combine(zone, "abcd", ".trash-1-x")) || new FileInfo(Path.Combine(zone, "abcd", ".trash-1-x")).LinkTarget is not null);
        }
        finally { File.SetUnixFileMode(victim, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    [Fact]
    public void A_folder_with_a_newline_in_its_name_and_a_lock_that_is_a_directory_do_not_stop_a_zone_being_emptied()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "needs Linux");
        var zone = Path.Combine(_dir, "odd-zone");
        var odd = Path.Combine(zone, "ab\ncd");
        Directory.CreateDirectory(Path.Combine(odd, "used"));
        var stamp = Path.Combine(odd, "used", "tool-node@20");
        File.WriteAllText(stamp, "");
        Age(stamp, TimeSpan.FromDays(40));
        var blocked = Path.Combine(zone, "eeee");
        Directory.CreateDirectory(Path.Combine(blocked, ".store.lock"));
        Directory.CreateDirectory(Path.Combine(blocked, "used"));
        var stamp2 = Path.Combine(blocked, "used", "tool-node@20");
        File.WriteAllText(stamp2, "");
        Age(stamp2, TimeSpan.FromDays(40));
        With(("ILD_TOOLS_ROOT", zone));

        var result = Run("prune", "orphan", "unused-days=30");

        Assert.True(result.ExitCode == 0, result.StdErr);
        Assert.Contains("\"kind\":\"zone\"", result.StdOut);
        Assert.Empty(Directory.GetFileSystemEntries(zone));
        Assert.False(Directory.Exists("cd"), "the second half of a split name is not a folder of its own");
    }

    [Fact]
    public void A_removal_that_fails_leaves_nothing_that_looks_installed_and_the_next_pass_goes_on()
    {
        Run("tool=node@20");
        Run("tool=python@3.12");
        Age(Stamp("tool-node@20"), TimeSpan.FromDays(31));
        Age(Installs("node", "20.0"), TimeSpan.FromDays(31));
        WriteExecutable("rm", """
            #!/bin/bash
            if [ -n "${FAKE_RM_FAIL:-}" ] && [[ "$*" == *.trash-* ]]; then exit 1; fi
            exec /bin/rm "$@"
            """);
        With(("FAKE_RM_FAIL", "1"));

        var failed = Run("prune", "unused-days=30");

        Assert.True(failed.ExitCode == 0, failed.StdErr);
        Assert.False(Directory.Exists(Installs("node", "20.0")), "a half-deleted folder must not keep its name");
        Assert.Contains(Directory.GetDirectories(Path.GetDirectoryName(Installs("node", "20.0"))!, ".trash-*"), _ => true);

        With(("FAKE_RM_FAIL", ""));
        var next = Run("prune", "unused-days=30");

        Assert.True(next.ExitCode == 0, next.StdErr);
        Assert.Empty(Directory.GetDirectories(Path.Combine(Root, "mise", "installs"), ".trash-*", SearchOption.AllDirectories));
        Assert.True(Directory.Exists(Installs("python", "3.12.0")));
    }

    [Fact]
    public void A_tool_asked_for_is_stamped_again_after_its_install()
    {
        Run("tool=node@20");
        var stamp = Stamp("tool-node@20");
        Age(stamp, TimeSpan.FromDays(31));

        Run("tool=node@20");

        Assert.True(File.GetLastWriteTimeUtc(stamp) > DateTime.UtcNow.AddMinutes(-5));
    }

    // -- The minimum release age ------------------------------------------------------------------------------------------

    private void Refreshing(string releases, string days = "7")
        => With(("ILD_TOOLS_REFRESH_SECONDS", "0"), ("ILD_TOOLS_MIN_RELEASE_AGE_DAYS", days), ("FAKE_RELEASES", releases), ("FAKE_LATEST", "99.9"));

    [Fact]
    public void A_newer_version_younger_than_the_minimum_age_is_not_adopted_and_nothing_is_said_of_it()
    {
        Run("tool=node@24");
        Refreshing("24.5:3");

        var result = Run("tool=node@24");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("24.0", VersionOf(result.StdOut));
        Assert.Equal(["node@24"], Installs());
        Assert.DoesNotContain("ild:", result.StdErr);
    }

    [Fact]
    public void A_version_old_enough_is_adopted()
    {
        Run("tool=node@24");
        Refreshing("24.5:8");

        Assert.Equal("24.5.0", VersionOf(Run("tool=node@24").StdOut));
    }

    [Fact]
    public void Of_two_newer_versions_the_old_enough_one_wins_over_the_newest()
    {
        Run("tool=node@24");
        Refreshing("24.4:10,24.5:3");

        var result = Run("tool=node@24");

        Assert.Equal("24.4.0", VersionOf(result.StdOut));
        Assert.Equal(["node@24", "node@24.4"], Installs());
    }

    [Fact]
    public void A_minimum_age_of_zero_adopts_the_newest_at_once()
    {
        Run("tool=node@24");
        Refreshing("24.5:1", "0");
        With(("FAKE_LATEST", "24.5"));

        Assert.Equal("24.5.0", VersionOf(Run("tool=node@24").StdOut));
    }

    [Fact]
    public void A_first_install_is_not_held_back_by_the_minimum_age()
    {
        Refreshing("24.5:1");

        var result = Run("tool=node@24");

        Assert.Equal("24.0", VersionOf(result.StdOut));
        Assert.Equal(["node@24"], Installs());
        Assert.Empty(Asked());
    }

    [Fact]
    public void A_version_mise_lets_through_without_a_release_date_is_not_adopted_and_the_check_says_so()
    {
        Run("tool=node@24");
        Refreshing("24.4:9");
        With(("FAKE_UNDATED", "24.5"));

        var result = Run("tool=node@24");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("24.0", VersionOf(result.StdOut));
        Assert.Equal(["node@24"], Installs());
        Assert.Contains("ild: 24.5 of node@24 has no release date ILD can read", result.StdErr);
    }

    [Fact]
    public void A_list_of_versions_that_cannot_be_read_adopts_nothing_and_the_check_says_so()
    {
        Run("tool=node@24");
        Refreshing("24.5:9");
        With(("FAKE_LS_FAIL", "1"));

        var result = Run("tool=node@24");

        Assert.Equal("24.0", VersionOf(result.StdOut));
        Assert.Contains("keeping 24.0", result.StdErr);
    }

    [Theory]
    [InlineData("")]
    [InlineData("+00:00")]
    public void A_version_old_enough_by_a_date_with_no_zone_or_a_numeric_offset_is_adopted(string zone)
    {
        Run("tool=node@24");
        Refreshing("24.5:9");
        With(("FAKE_ZONE", zone));

        Assert.Equal("24.5.0", VersionOf(Run("tool=node@24").StdOut));
    }

    [Fact]
    public void A_latest_spec_is_adopted_once_a_version_of_it_is_old_enough_and_not_before()
    {
        Run("tool=node@latest");
        Refreshing("24.5:3");
        Assert.Equal("1.0", VersionOf(Run("tool=node@latest").StdOut));

        Refreshing("24.5:9");
        var result = Run("tool=node@latest");

        Assert.Equal("24.5.0", VersionOf(result.StdOut));
        Assert.DoesNotContain("no release date", result.StdErr);
    }

    [Fact]
    public void A_rust_channel_keeps_its_first_install_and_is_not_asked_about_or_warned_of()
    {
        Run("tool=rust@stable");
        With(("ILD_TOOLS_REFRESH_SECONDS", "0"), ("FAKE_LATEST", "stable"));

        var result = Run("tool=rust@stable");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["rust@stable"], Installs());
        Assert.Empty(Asked());
        Assert.DoesNotContain("ild:", result.StdErr);
    }

    [Fact]
    public void A_young_version_with_a_zone_less_date_is_still_not_adopted()
    {
        Run("tool=node@24");
        Refreshing("24.5:3");
        With(("FAKE_ZONE", ""));

        Assert.Equal("24.0", VersionOf(Run("tool=node@24").StdOut));
    }

    [Fact]
    public void A_version_without_a_release_date_is_adopted_when_the_minimum_age_is_zero()
    {
        Run("tool=node@24");
        Refreshing("24.4:9", "0");
        With(("FAKE_LATEST", "24.5"), ("FAKE_UNDATED", "24.5"));

        Assert.Equal("24.5.0", VersionOf(Run("tool=node@24").StdOut));
    }

    // -- Tools listed in Settings --------------------------------------------------

    private (int ExitCode, string StdOut, string StdErr) RunUserScript(string script, bool installed = false)
    {
        _environment = new Dictionary<string, string>
        {
            ["ILD_TOOL_SCRIPT"] = script,
            ["ILD_TOOL_BIN"] = "bin",
            ["ILD_TOOL_INSTALLED"] = installed ? "1" : "",
            ["ILD_TOOL_INSTALLED_VERSION"] = installed ? "1.0" : "",
        };
        return Run("usertool", "script");
    }

    private const string InstallsWidget = """
        [ "$ILD_TOOL_INSTALLED_VERSION" != 1.0 ] || exit 200
        mkdir -p "$ILD_TOOL_DIR/bin"; touch "$ILD_TOOL_DIR/bin/widget"; echo 1.0 > "$ILD_TOOL_VERSION_FILE"
        """;

    [Fact]
    public void A_listed_tools_script_installs_into_current_and_reports_its_version_and_program_folder()
    {
        var result = RunUserScript(InstallsWidget);

        Assert.True(result.ExitCode == 0, result.StdErr);
        var line = JsonNode.Parse(result.StdOut.Trim())!;
        Assert.Equal("userTool", line["kind"]!.GetValue<string>());
        Assert.Equal("1.0", line["version"]!.GetValue<string>());
        Assert.Equal([$"{Root}/current/bin"], line["path"]!.AsArray().Select(p => p!.GetValue<string>()));
        Assert.Equal(0, Run("usertool", "check").ExitCode);
    }

    [Theory]
    [InlineData(InstallsWidget, true, 200)]
    // Nothing newer than a version that is not there, and a command that fails with more after it.
    [InlineData("exit 200", false, 1)]
    [InlineData("mkdir -p \"$ILD_TOOL_DIR/bin\"; false; echo done", false, 1)]
    public void A_listed_tools_script_that_installs_nothing_leaves_its_zone_empty(string script, bool installed, int exitCode)
    {
        var result = RunUserScript(script, installed);

        Assert.True(result.ExitCode == exitCode, result.StdErr);
        Assert.Equal("", result.StdOut.Trim());
        Assert.Empty(Directory.EnumerateFileSystemEntries(Root));
        Assert.Equal(RunToolStore.ZoneEmpty, Run("usertool", "check").ExitCode);
    }

    [Fact]
    public void A_tool_listed_by_name_is_reached_through_current_and_installed_again_only_when_newer()
    {
        _environment = new Dictionary<string, string> { ["FAKE_ALIAS"] = "latest" };
        var first = Run("usertool", "mise", "node@latest");

        Assert.True(first.ExitCode == 0, first.StdErr);
        var line = JsonNode.Parse(first.StdOut.Trim())!;
        Assert.Equal("1.0", line["version"]!.GetValue<string>());
        Assert.Equal([$"{Root}/current/bin"], line["path"]!.AsArray().Select(p => p!.GetValue<string>()));
        Assert.Equal($"{Root}/current", line["env"]!["FOO_HOME"]!.GetValue<string>());
        Assert.True(Directory.Exists(Path.Combine(Root, "current", "bin")));

        _environment = new Dictionary<string, string> { ["ILD_TOOL_INSTALLED"] = "1", ["ILD_TOOL_INSTALLED_VERSION"] = "1.0", ["FAKE_LATEST"] = "1.0" };
        Assert.Equal(RunToolStore.NothingNewer, Run("usertool", "mise", "node@latest").ExitCode);

        // A look that could not be made is not one that found nothing.
        _environment = new Dictionary<string, string> { ["ILD_TOOL_INSTALLED"] = "1", ["ILD_TOOL_INSTALLED_VERSION"] = "1.0", ["FAKE_LATEST_FAIL"] = "1" };
        var unchecked_ = Run("usertool", "mise", "node@latest");
        Assert.True(unchecked_.ExitCode == 1, unchecked_.StdErr);
        Assert.Contains("could not check what node@latest resolves to now", unchecked_.StdErr);
    }

    [Fact]
    public void A_listed_tool_another_ild_looks_at_is_left_by_the_prune_of_one_that_does_not_list_it()
    {
        Assert.Equal(0, RunUserScript(InstallsWidget).ExitCode);
        foreach (var entry in Directory.GetFileSystemEntries(Root, "*", SearchOption.AllDirectories).Where(e => new FileInfo(e).LinkTarget is null))
            Age(entry, TimeSpan.FromDays(60));
        Age(Root, TimeSpan.FromDays(60));
        _environment = new Dictionary<string, string>();

        Assert.Equal(0, Run("usertool", "check").ExitCode);
        Assert.Equal("", Run("prune", "orphan", "unused-days=30").StdOut.Trim());
        Assert.Equal(0, Run("usertool", "check").ExitCode);
    }
}
