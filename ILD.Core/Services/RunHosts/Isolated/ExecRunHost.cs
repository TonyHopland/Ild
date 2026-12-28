using System.Globalization;
using ILD.Core.Services.Implementations.Files;
using ILD.Core.Services.RunHosts.Local;
using System.Collections.Concurrent;
using System.Collections;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Implementations.ModelGateway;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts.Tools;
using Microsoft.Extensions.Logging;
using Porta.Pty;

namespace ILD.Core.Services.RunHosts.Isolated;

/// <summary>Whose environment a command runs in: a run's own pod or container, or a chat's folder in the shared chat container.</summary>
public readonly record struct ExecOwner(Guid Id, bool Chat)
{
    public static implicit operator ExecOwner(Guid run) => new(run, false);

    public string Home => Chat ? RunPaths.ChatHome(Id) : RunPaths.HomeDirectory(Id);
}

/// <summary>A run (or, with <paramref name="Chat"/>, the container every chat shares) whose pod or container has a direct route to the network now: network mode Off.</summary>
public sealed record DirectRoute(Guid OwnerId, bool Chat);

/// <summary>
/// What the run hosts that put each loop run in an environment of its own (a Kubernetes pod, a container) share: the
/// agent's processes are commands exec'd there, its files are read and written the same way, and code goes in and out
/// as bundles, so the environment never holds the git credential or the mirror. A subclass supplies the exec
/// transport and the lifecycle of the environment: how it is made, found, deleted and swept.
/// </summary>
public abstract partial class ExecRunHost(IProcessRunner runner, ILogger? logger) : IRunHost, IRunHostOperator, IRunSweep, ISignInTerminalHost
{
    /// <summary>How much of what a run holds or prints ILD reads before it stops.</summary>
    public RunReadLimits ReadLimits { get; init; } = RunReadLimits.Default;

    // Each command is a process group of its own, recorded under a name, so it can be killed as a group
    // without a connection to the command: the runtime does not reliably kill what an exec ran when its stream closes.
    // Arguments: the directory, the command's name, the file its environment is sourced from and removed ("" for none), the entries put in
    // front of its PATH ("" for none), then the command. The environment travels in the file or in the exec's own field, never in the command.
    private const string CommandWrapper = $$"""
        dir=$1; id=$2; envfile=$3; pathprefix=$4; shift 4
        cd -- "$dir" || { [ -z "$envfile" ] || rm -f -- "$envfile"; exit 126; }
        {{EnvironmentPrologue}}
        {{EgressRelayScript}}
        mkdir -p -- "{{RunPaths.ProcessDirectory}}/${id%/*}"
        exec setsid -w sh -c 'f={{RunPaths.ProcessDirectory}}/$1; shift; echo $$ > "$f"; "$@"; rc=$?; rm -f -- "$f"; exit $rc' sh "$id" "$@"
        """;

    private const string EnvironmentPrologue = """
        if [ -n "$envfile" ]; then . "$envfile"; rm -f -- "$envfile"; fi
        if [ -n "$pathprefix" ]; then PATH="$pathprefix:$PATH"; export PATH; fi
        """;

    /// <summary>
    /// Puts a relay on the environment's own loopback between a launch and ILD's egress proxy, and points the launch's proxy variables at it.
    /// The relay adds the launch's proxy credential to each request, so a client that sends none (a browser, a JVM) is still the launch's
    /// to the proxy. One relay per credential, kept for the next launch that holds the same one, so it carries nothing of a launch. The credential reaches the relay in its
    /// environment, set by the shell itself: never in a command line. Without socat or bash the variables stay as they are, naming the
    /// proxy with the credential. The relay's port, its retries included, stays in 10000-19999: previews choose theirs from 20000-29999
    /// on the same loopback.
    /// </summary>
    internal const string EgressRelayScript = $$"""
        case "${HTTP_PROXY:-}" in "http://{{ILD.Core.Services.Implementations.Network.EgressCredentials.User}}:"*@*)
            relay_dir="${ILD_EGRESS_RELAY_DIR:-{{RunPaths.StateDirectory}}/egress}"
            relay_to="${HTTP_PROXY#http://}"; relay_to="${relay_to%/}"
            if command -v socat >/dev/null 2>&1 && command -v bash >/dev/null 2>&1 && mkdir -p -- "$relay_dir" 2>/dev/null; then
                relay_key=$(printf %s "$relay_to" | cksum | cut -d" " -f1)
                exec 9>"$relay_dir/lock"; flock 9 2>/dev/null
                relay_pid=$(cat "$relay_dir/$relay_key.pid" 2>/dev/null); relay_port=$(cat "$relay_dir/$relay_key.port" 2>/dev/null)
                if [ -z "$relay_pid" ] || [ -z "$relay_port" ] || ! grep -qs socat "/proc/$relay_pid/cmdline"; then
                    [ -f "$relay_dir/relay.sh" ] || printf "%s\n" 'IFS= read -r -t 30 line || exit 0
        exec 3<>"/dev/tcp/${ILD_RELAY_UPSTREAM%:*}/${ILD_RELAY_UPSTREAM##*:}" || exit 0
        printf "%s\nProxy-Authorization: Basic %s\r\n" "$line" "$ILD_RELAY_AUTH" >&3
        exec socat STDIO FD:3' > "$relay_dir/relay.sh"
                    relay_port=$(( 10000 + relay_key % 9900 )); relay_try=0; relay_up=
                    while [ -z "$relay_up" ] && [ "$relay_try" -lt 20 ]; do
                        if ! bash -c "exec 3<>/dev/tcp/127.0.0.1/$relay_port" 2>/dev/null; then
                            (
                                ILD_RELAY_AUTH=$(printf %s "${relay_to%%@*}" | base64 -w0); ILD_RELAY_UPSTREAM=${relay_to#*@}
                                export ILD_RELAY_AUTH ILD_RELAY_UPSTREAM
                                exec setsid socat "TCP-LISTEN:$relay_port,bind=127.0.0.1,reuseaddr,fork" "EXEC:bash $relay_dir/relay.sh,nofork"
                            ) </dev/null >/dev/null 2>&1 9>&- &
                            relay_pid=$!; relay_wait=0
                            while kill -0 "$relay_pid" 2>/dev/null && [ "$relay_wait" -lt 40 ]; do
                                if bash -c "exec 3<>/dev/tcp/127.0.0.1/$relay_port" 2>/dev/null; then relay_up=1; break; fi
                                sleep 0.05; relay_wait=$((relay_wait+1))
                            done
                            [ -n "$relay_up" ] || kill "$relay_pid" 2>/dev/null
                        fi
                        [ -n "$relay_up" ] || { relay_port=$((relay_port+1)); relay_try=$((relay_try+1)); }
                    done
                    if [ -n "$relay_up" ]; then echo "$relay_pid" > "$relay_dir/$relay_key.pid"; echo "$relay_port" > "$relay_dir/$relay_key.port"; else relay_port=; fi
                fi
                exec 9>&-
                if [ -n "$relay_port" ]; then
                    for relay_var in HTTP_PROXY HTTPS_PROXY ALL_PROXY http_proxy https_proxy all_proxy; do export "$relay_var=http://127.0.0.1:$relay_port"; done
                fi
            fi ;;
        esac
        """;

    /// <summary>
    /// Writes stdin to <c>$1</c>, which only its owner can read: the file holds the environment of a command whose wrapper sources and removes it.
    /// The mode is set before anything is written, whatever the umask of the exec is.
    /// </summary>
    internal const string WriteEnvironmentFileScript = """
        mkdir -p -- "$(dirname -- "$1")" || exit
        umask 077
        rm -f -- "$1" && cat > "$1" && chmod 0600 -- "$1"
        """;

    internal const string TerminalWrapper = $$"""
        cd -- "$1" || { [ -z "$2" ] || rm -f -- "$2"; exit 126; }
        envfile=$2; pathprefix=$3; session=$4; shift 4
        {{EnvironmentPrologue}}
        {{EgressRelayScript}}
        if [ "$(ps -o sid= -p $$ 2>/dev/null | tr -d ' ')" = "$$" ] && mkdir -p -- "{{RunPaths.ProcessDirectory}}/${session%/*}" 2>/dev/null; then
            f={{RunPaths.ProcessDirectory}}/$session; echo $$ > "$f"
            if [ -e "$f.end" ]; then rm -f -- "$f" "$f.end"; exit 0; fi
            "$@"; rc=$?; rm -f -- "$f"; exit $rc
        fi
        [ ! -e "{{RunPaths.ProcessDirectory}}/$session.end" ] || exit 0
        exec "$@"
        """;

    /// <summary>
    /// Ends the terminal whose session the wrapper recorded under <c>$1</c>: the shell and everything it started. Closing the
    /// exec's stream does not do it on every engine, and a shell left behind keeps running in the run.
    /// A wrapper still setting up has recorded nothing, so the end is marked first: the wrapper then starts nothing.
    /// What an agent's CLI started in sessions of its own is found by <see cref="AgentTerminalMark"/>, which a shell's has not.
    /// Those are looked for again until none is left, as one may start another meanwhile; exits 1 when some outlast that.
    /// </summary>
    internal const string EndTerminalScript = $$"""
        f={{RunPaths.ProcessDirectory}}/$1
        mkdir -p -- "${f%/*}" 2>/dev/null && : > "$f.end"
        sid=
        if [ -f "$f" ]; then sid=$(cat -- "$f"); rm -f -- "$f" "$f.end"; fi
        case "$sid" in *[!0-9]*) sid= ;; esac
        if [ -n "$sid" ]; then
            pkill -HUP -s "$sid" 2>/dev/null
            i=0
            while pgrep -s "$sid" >/dev/null 2>&1 && [ "$i" -lt 20 ]; do sleep 0.1; i=$((i+1)); done
            pkill -KILL -s "$sid" 2>/dev/null
        fi
        pass=0
        while [ "$pass" -lt 50 ]; do
            left=
            for e in /proc/[0-9]*/environ; do
                tr '\0' '\n' 2>/dev/null < "$e" | grep -qxF "{{AgentTerminalMark.Variable}}=$1" || continue
                p=${e%/environ}
                kill -s KILL "${p#/proc/}" 2>/dev/null
                left="$left ${p#/proc/}"
            done
            [ -n "$left" ] || exit 0
            sleep 0.1; pass=$((pass+1))
        done
        echo "processes still running:$left" >&2
        exit 1
        """;

    private const string KillCommandScript = $$"""
        f={{RunPaths.ProcessDirectory}}/$1
        [ -f "$f" ] || exit 0
        pid=$(cat -- "$f"); rm -f -- "$f"
        case "$pid" in ''|*[!0-9]*) exit 0 ;; esac
        kill -s TERM -- "-$pid" 2>/dev/null
        i=0
        while kill -0 -- "-$pid" 2>/dev/null && [ "$i" -lt 50 ]; do sleep 0.1; i=$((i+1)); done
        kill -s KILL -- "-$pid" 2>/dev/null
        exit 0
        """;

    internal const string KillAllScript = $$"""
        n=0; pids=
        for f in "{{RunPaths.ProcessDirectory}}/$1"/*; do
            [ -f "$f" ] || continue
            pid=$(cat -- "$f" 2>/dev/null); rm -f -- "$f"
            case "$pid" in ''|*[!0-9]*) continue ;; esac
            kill -0 -- "-$pid" 2>/dev/null || continue
            kill -s TERM -- "-$pid" 2>/dev/null; n=$((n+1)); pids="$pids $pid"
        done
        i=0
        while [ "$i" -lt 50 ]; do
            alive=
            for pid in $pids; do kill -0 -- "-$pid" 2>/dev/null && alive=1; done
            [ -z "$alive" ] && break
            sleep 0.1; i=$((i+1))
        done
        for pid in $pids; do kill -s KILL -- "-$pid" 2>/dev/null; done
        echo "$n"
        """;

    /// <summary>
    /// Writes stdin to <c>$1</c>. A normal write (<c>$2</c> = rw) truncates and writes the file in place, so its mode and
    /// hard links stay, and refuses a symbolic link, whose target ILD cannot check from outside. A read-only write
    /// (<c>$2</c> = ro) replaces the file with a 0444 one, and an executable one (<c>$2</c> = rx) with a 0555 one. One for its
    /// owner alone (<c>$2</c> = own) replaces the file and closes its folder to everyone else.
    /// </summary>
    internal const string WriteFileScript = """
        mkdir -p -- "$(dirname -- "$1")" || exit
        if [ "$2" = ro ] || [ "$2" = rx ]; then
            mode=0444; [ "$2" = rx ] && mode=0555
            rm -f -- "$1" && cat > "$1" && chmod "$mode" -- "$1"
        elif [ "$2" = own ]; then
            umask 077
            rm -f -- "$1" && cat > "$1" && { chmod go-rwx -- "$(dirname -- "$1")" 2>/dev/null || :; }
        else
            [ ! -L "$1" ] || { echo "$1 is a symbolic link" >&2; exit 4; }
            cat > "$1"
        fi
        """;

    // $1 the file, $2 a new file beside it: given the old one's mode by copying it first, then filled from stdin.
    internal const string WriteBesideScript = """
        mkdir -p -- "$(dirname -- "$1")" || exit
        [ ! -L "$1" ] || { echo "$1 is a symbolic link" >&2; exit 4; }
        [ ! -f "$1" ] || cp -p -- "$1" "$2" || exit
        cat > "$2"
        """;

    // $1 the file, $2 what was written beside it, $3 the bytes it must hold.
    internal const string MoveIntoPlaceScript = """
        [ "$(wc -c < "$2")" -eq "$3" ] || { echo "$1 did not arrive whole" >&2; exit 5; }
        [ ! -L "$1" ] && [ ! -d "$1" ] || { echo "$1 is not a file" >&2; exit 4; }
        mv -f -- "$2" "$1"
        """;

    /// <summary>
    /// Makes the run's or chat's environment answer the declared forwards (docs/adr/0020) on its own loopback, as ILD
    /// does under <c>dotnet run</c>: one socat per forward listens on <c>127.0.0.1:&lt;local port&gt;</c> and tunnels each
    /// connection to the destination through ILD's egress proxy with <c>CONNECT</c>, so the proxy judges and logs it
    /// as it does every other. A forward with an address (see <see cref="HostsScript"/>) also gets a relay on
    /// <c>&lt;address&gt;:&lt;destination port&gt;</c>, so a client that connects to the forward's real name and port reaches it
    /// and a TLS client checks the certificate against that name. Idempotent: a relay that is running for the same
    /// destination is left alone, one for a changed or deleted forward is stopped. Arguments: the proxy's host and
    /// port, then local port, host, port and address (<c>-</c> for none) per forward. Stdin: the proxy credential
    /// (<c>user:token</c>) the relays present, which is never an argument; nothing for none.
    /// </summary>
    internal const string ForwardsScript = """
        dir="${ILD_FORWARDS_DIR:-/tmp/ild-forwards}"; mkdir -p "$dir"
        proxy_host=$1; proxy_port=$2; shift 2
        proxy_auth=; IFS= read -r -t 5 proxy_auth || true
        want=" "
        relay() {
            key=$1; bind=$2; listen=$3; spec=$4
            want="$want$key "
            if [ -f "$dir/$key.pid" ] && kill -0 "$(cat "$dir/$key.pid")" 2>/dev/null \
                && [ "$(cat "$dir/$key.spec" 2>/dev/null)" = "$spec${proxy_auth:+ auth}" ]; then
                return
            fi
            [ -f "$dir/$key.pid" ] && kill "$(cat "$dir/$key.pid")" 2>/dev/null
            setsid socat "TCP-LISTEN:$listen,bind=$bind,reuseaddr,fork" \
                "PROXY:$proxy_host:$spec,proxyport=$proxy_port${proxy_auth:+,proxyauth=$proxy_auth}" </dev/null >/dev/null 2>&1 &
            echo "$!" > "$dir/$key.pid"; echo "$spec${proxy_auth:+ auth}" > "$dir/$key.spec"
        }
        while [ "$#" -ge 4 ]; do
            local_port=$1; host=$2; port=$3; addr=$4; shift 4
            relay "$local_port" 127.0.0.1 "$local_port" "$host:$port"
            [ "$addr" = "-" ] || relay "${addr}_$port" "$addr" "$port" "$host:$port"
        done
        for f in "$dir"/*.pid; do
            [ -e "$f" ] || continue
            key=$(basename "$f" .pid)
            case "$want" in *" $key "*) ;; *) kill "$(cat "$f")" 2>/dev/null; rm -f "$f" "$dir/$key.spec" ;; esac
        done
        exit 0
        """;

    /// <summary>
    /// Maps each forward's host name to its own loopback address in the environment's hosts file, in a block between
    /// the marker lines that it replaces and removes when no forward is left; every other line stays. The file is
    /// written in place, since the engines bind-mount it and it cannot be renamed over. Arguments: address and host
    /// per forward. Exits 3, changing nothing, when the file cannot be written (kubelet's is root's in a pod whose
    /// commands do not run as root); the caller then keeps the loopback form only.
    /// </summary>
    internal const string HostsScript = """
        PATH=/usr/sbin:/usr/bin:/sbin:/bin; export PATH
        f="${ILD_HOSTS_FILE:-/etc/hosts}"
        [ -w "$f" ] || exit 3
        tmp=$(/usr/bin/mktemp) || exit 1
        trap '/usr/bin/rm -f "$tmp"' EXIT
        /usr/bin/awk '/^# ild-forwards begin$/ { skip = 1; next } /^# ild-forwards end$/ { skip = 0; next } !skip' "$f" > "$tmp" || exit 1
        if [ "$#" -ge 2 ]; then
            echo "# ild-forwards begin" >> "$tmp"
            while [ "$#" -ge 2 ]; do printf '%s %s\n' "$1" "$2" >> "$tmp"; shift 2; done
            echo "# ild-forwards end" >> "$tmp"
        fi
        /usr/bin/cmp -s "$tmp" "$f" && exit 0
        /usr/bin/cat "$tmp" > "$f" || exit 3
        """;

    /// <summary>
    /// Runs <see cref="HostsScript"/>. By default as the user commands run as; a host whose engine makes the hosts file
    /// root's but lets root write it without a capability runs it as root.
    /// </summary>
    private async Task<RunHostOutput> RunHostsScriptAsync(ExecOwner owner, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        if (!HostsFileIsRoots) return await RunScriptAsync(owner, HostsScript, arguments, ct);
        using var exec = await OpenExecStreamAsync(owner, IldScript("/bin/bash", HostsScript, arguments.ToArray()), RootEnvironment, stdin: false, tty: false, asRoot: true, ct);
        var output = new StreamReader(exec.Stdout).ReadToEndAsync(ct);
        var error = new StreamReader(exec.Stderr!).ReadToEndAsync(ct);
        var status = await exec.Status;
        await Task.WhenAll(output, error);
        return new RunHostOutput(status ?? -1, await output, await error);
    }

    /// <summary>
    /// Whether the engine makes the hosts file root's in each environment and lets root write it without a capability, as it does
    /// resolv.conf: <see cref="HostsScript"/> then runs as root, and the environment keeps its capabilities and its commands their user.
    /// </summary>
    protected virtual bool HostsFileIsRoots => false;

    /// <inheritdoc cref="IRunHostOperator.GetStatsAsync"/>
    public virtual Task<ContainerStats?> GetStatsAsync(Guid owner, CancellationToken ct = default) => Task.FromResult<ContainerStats?>(null);

    /// <summary>What ILD's own execs as root start with: the environment's PATH has directories the agent writes, which root must not run from.</summary>
    protected static readonly IReadOnlyDictionary<string, string> RootEnvironment = new Dictionary<string, string> { ["PATH"] = FixedPath };

    // The owners whose hosts file could not be written, so that is logged once and not on every command.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ExecOwner, bool> _hostsUnwritable = new();

    // A forward's host goes into a socat address, where a comma or a colon would be read as an option or a field.
    private static readonly Regex ForwardHost = new(@"^[A-Za-z0-9]([A-Za-z0-9.\-]*[A-Za-z0-9])?$", RegexOptions.Compiled);

    /// <summary>The declared forwards, read when a command or terminal starts in a run or chat; null runs with none.</summary>
    public Func<CancellationToken, Task<IReadOnlyList<RunForward>>>? Forwards { get; init; }

    /// <summary>Checks, from the first environment made, that the network leaves no way out but the proxy; null runs no probe.</summary>
    public ILD.Core.Services.Implementations.Network.NetworkEnforcementProbe? Probe { get; init; }

    /// <summary>What the egress proxy refused each toolchain installer, to name in a failed install; null where the host has none.</summary>
    public ILD.Core.Services.Implementations.Network.InstallerRefusals? Refusals { get; init; }

    // The environments that were given relays, so one whose forwards all went is cleaned up, and one that never had
    // any costs no extra exec per command.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ExecOwner, bool> _forwarded = new();

    /// <summary>Brings the relays in <paramref name="owner"/>'s environment in line with the declared forwards. A failure is logged, never thrown: a command that needs no forward must still start.</summary>
    private async Task SyncForwardsAsync(ExecOwner owner, CancellationToken ct)
    {
        if (Forwards is null) return;
        try
        {
            var forwards = (await Forwards(ct)).Where(f => ForwardHost.IsMatch(f.Host) && f.LocalPort is > 0 and <= 65535 && f.Port is > 0 and <= 65535).ToList();
            if (forwards.Count == 0 && !_forwarded.ContainsKey(owner)) return;
            var arguments = new List<string> { new Uri(IldUrl).Host, EgressProxyPort.ToString(System.Globalization.CultureInfo.InvariantCulture) };
            var addresses = await MapForwardHostsAsync(owner, forwards, ct);
            foreach (var f in forwards)
                arguments.AddRange([f.LocalPort.ToString(System.Globalization.CultureInfo.InvariantCulture), f.Host, f.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), addresses.GetValueOrDefault(f.Host, "-")]);
            var result = await RunForwardsScriptAsync(owner, arguments, ct);
            if (result.ExitCode != 0)
                Logger?.LogWarning("Could not start the forwards in the {Noun} of {Owner}: {Error}", Noun, owner.Id, result.StdErr.Trim());
            if (forwards.Count > 0) _forwarded[owner] = true; else _forwarded.TryRemove(owner, out _);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger?.LogWarning(ex, "Could not start the forwards in the {Noun} of {Owner}", Noun, owner.Id);
        }
    }

    private async Task<RunHostOutput> RunForwardsScriptAsync(ExecOwner owner, List<string> arguments, CancellationToken ct)
    {
        if (EgressProxyPort <= 0) return await RunScriptAsync(owner, ForwardsScript, arguments, ct);
        var scope = new ILD.Core.Services.Implementations.Network.LaunchScope(
            owner.Chat ? ILD.Core.Services.Implementations.Network.LaunchKind.Chat : ILD.Core.Services.Implementations.Network.LaunchKind.Run, owner.Id);
        using var credential = new MemoryStream(Encoding.UTF8.GetBytes($"{ILD.Core.Services.Implementations.Network.EgressCredentials.User}:{Credentials.Mint(scope)}\n"));
        return await ExecAsync(owner, IldScript("/bin/bash", ForwardsScript, arguments.ToArray()), credential, null, ct);
    }

    /// <summary>
    /// Writes the forward hosts' addresses into the environment's hosts file, and returns the address of each host that
    /// has one: none when the file cannot be written, which is logged once per environment. Docker rewrites the file
    /// when a container joins or leaves a network (opening or closing the direct route), so the block is written
    /// again by the next sync, which runs before every command.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, string>> MapForwardHostsAsync(ExecOwner owner, IReadOnlyList<RunForward> forwards, CancellationToken ct)
    {
        var addresses = ForwardAddresses.Allocate(forwards.Select(f => f.Host));
        var arguments = addresses.SelectMany(a => new[] { a.Value, a.Key }).ToList();
        if (arguments.Count == 0 && !_forwarded.ContainsKey(owner)) return addresses;
        var result = await RunHostsScriptAsync(owner, arguments, ct);
        if (result.ExitCode == 0) { _hostsUnwritable.TryRemove(owner, out _); return addresses; }
        if (_hostsUnwritable.TryAdd(owner, true))
            Logger?.LogWarning("The hosts file of the {Noun} of {Owner} cannot be written, so its forwards answer on 127.0.0.1 and their local port only{Error}",
                Noun, owner.Id, result.ExitCode == 3 ? "" : ": " + result.StdErr.Trim());
        return new Dictionary<string, string>();
    }

    private protected readonly ILogger? Logger = logger;

    /// <summary>The directory of ILD's that holds the files a launch is given to read.</summary>
    internal Func<string> AgentReadRoot { get; init; } = () => AgentIsolation.AgentReadRoot;

    /// <summary>The runs whose environments are kept whatever the caller of <see cref="ListLeftoversAsync"/> says is live: those that have not ended, a failed one included, since it can be retried in the environment it has.</summary>
    /// <summary>What signs the egress proxy credential of each launch (<see cref="ILD.Core.Services.Implementations.Network.EgressCredentials"/>); a key of its own, which no proxy verifies, until the host is given ILD's.</summary>
    public ILD.Core.Services.Implementations.Network.EgressCredentials Credentials { get; init; } = ILD.Core.Services.Implementations.Network.EgressCredentials.Random();

    internal Func<CancellationToken, Task<IReadOnlySet<Guid>>> RetainedRuns { get; init; } = _ => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>());

    public abstract RunHostKind Kind { get; }

    /// <summary>The <see cref="RunLeftover.Kind"/> of what this host's sweep finds.</summary>
    public abstract string LeftoverKind { get; }

    public abstract TimeSpan SweepInterval { get; }

    /// <summary>Puts away what the host keeps outside ILD when it stops; a host that keeps nothing there does nothing.</summary>
    public virtual Task ShutdownAsync(CancellationToken ct) => Task.CompletedTask;

    /// <summary>The name an editor attaches to for the run whose directory is <paramref name="path"/>; null for a host with no container to attach to.</summary>
    public virtual string? AttachTargetFor(string? path) => null;

    /// <summary>What the environment is called in messages: "pod" or "container".</summary>
    protected abstract string Noun { get; }

    /// <summary>ILD's address as the run reaches it: where the model gateway and the MCP endpoint are.</summary>
    protected abstract string IldUrl { get; }

    /// <summary>
    /// ILD's URL as a run is given it. A run's <c>NO_PROXY</c> names ILD's host and most clients match it as a suffix, so a host that
    /// is a suffix of <c>preview.ild</c> (compose's <c>ild</c>) would send every agent preview around the proxy: runs reach ILD
    /// as <c>&lt;host&gt;-api</c> then, which the environment maps to the same address.
    /// </summary>
    internal static string RunFacingUrl(string ildUrl)
    {
        var uri = new Uri(ildUrl);
        return RunFacingHost(uri.Host) == uri.Host ? ildUrl : new UriBuilder(uri) { Host = RunFacingHost(uri.Host) }.Uri.ToString().TrimEnd('/');
    }

    public static string RunFacingHost(string host)
        => ILD.Core.Services.Interfaces.PreviewProxyBase.AgentHost.Equals(host, StringComparison.OrdinalIgnoreCase)
            || ILD.Core.Services.Interfaces.PreviewProxyBase.AgentHost.EndsWith("." + host, StringComparison.OrdinalIgnoreCase)
            ? host + "-api"
            : host;

    /// <summary>The addresses the cluster's API server answers on (the endpoints behind the <c>kubernetes</c> service); none where there is no cluster.</summary>
    public virtual Task<IReadOnlyList<System.Net.IPAddress>> ControlPlaneAddressesAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<System.Net.IPAddress>>([]);

    /// <summary>
    /// The addresses of the networks and pods this host made for runs, which the egress proxy, being on every one of them, must never
    /// dial for a run: another run's dev server or preview is there. Empty for a host that has none.
    /// </summary>
    public virtual Task<IReadOnlyList<ILD.Core.Services.Implementations.Network.IpRange>> IsolatedRangesAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<ILD.Core.Services.Implementations.Network.IpRange>>([]);

    /// <summary>The port of ILD's egress proxy; 0 when there is none.</summary>
    protected abstract int EgressProxyPort { get; }

    /// <summary>Whether this host keeps chats: whether a path under <see cref="RunPaths.ChatsRoot"/> is one of its own.</summary>
    public virtual bool HostsChats => false;

    /// <summary>Start a command in the pod or container called <paramref name="name"/>, with the streams it needs.</summary>
    /// <param name="environment">What the exec is started with, when <see cref="ExecTakesEnvironment"/>; otherwise null.</param>
    /// <param name="asRoot">As root, not as the user commands run as: only asked of an engine whose <see cref="HostsFileIsRoots"/>.</param>
    protected abstract Task<IExecStream> OpenExecInAsync(
        string name, IReadOnlyList<string> command, IReadOnlyDictionary<string, string>? environment, bool stdin, bool tty, bool asRoot, CancellationToken ct);

    /// <summary>What a host reads of a run's pod or container: whether it is there, and why it ended when it has.</summary>
    protected sealed record RunState(bool Found, RunTermination? Ended);

    /// <summary>The state of the run's pod or container, read from the host. Called before the host replaces or removes it.</summary>
    protected virtual Task<RunState> ReadRunStateAsync(Guid run, CancellationToken ct) => Task.FromResult(new RunState(Found: true, Ended: null));

    // What ended a run's pod or container, kept past its replacement: the reason goes with the old one.
    private readonly ConcurrentDictionary<Guid, (RunTermination Termination, DateTimeOffset RecordedAt)> _terminations = new();

    private static readonly TimeSpan TerminationKept = TimeSpan.FromHours(1);

    // Keeps what ended the run's pod or container, for a command that ends after it is replaced.
    protected void Remember(Guid run, RunTermination? termination)
    {
        if (termination is null) return;
        var now = DateTimeOffset.UtcNow;
        foreach (var (id, kept) in _terminations)
            if (now - kept.RecordedAt > TerminationKept) _terminations.TryRemove(id, out _);
        _terminations[run] = (termination, now);
    }

    // Before the host replaces or removes a pod or container that ended, its reason is read and kept: it goes with the old one.
    private async Task RememberEndingAsync(Guid run, CancellationToken ct)
    {
        try
        {
            Remember(run, (await ReadRunStateAsync(run, ct)).Ended);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger?.LogWarning(ex, "Could not ask the {Noun} of {Owner} why it ended before replacing it", Noun, run);
        }
    }

    public async Task<RunTermination?> GetTerminationAsync(Guid ownerId, DateTimeOffset? since = null, CancellationToken ct = default)
    {
        try
        {
            var state = await ReadRunStateAsync(ownerId, ct);
            // Gone is gone, whatever ended the one before it: a kept reason belongs to a pod that has since been replaced.
            if (!state.Found) return new RunTermination(RunTerminationKind.PodLost);
            Remember(ownerId, state.Ended);
            if (state.Ended is { } live) return Caused(live, DateTimeOffset.UtcNow, since);
            if (_terminations.TryGetValue(ownerId, out var kept)) return Caused(kept.Termination, kept.RecordedAt, since);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger?.LogWarning(ex, "Could not ask the {Noun} of {Owner} why it ended", Noun, ownerId);
            return null;
        }
    }

    // An ending before the command started is not what ended it; one with no time is told by when it was recorded.
    private static RunTermination? Caused(RunTermination termination, DateTimeOffset recordedAt, DateTimeOffset? since)
        => since is { } started && (termination.EndedAt ?? recordedAt) < started ? null : termination;

    /// <summary>What a run's pod or container is called.</summary>
    protected abstract string RunEnvironmentName(Guid run);

    /// <summary>
    /// Bring back a run's pod or container when <paramref name="failure"/>, met starting a command in it, shows that it stopped or
    /// ended: with all it held, so the command is tried once more. False when that is not what happened, and the failure stands.
    /// </summary>
    protected abstract Task<bool> ReviveRunAsync(Guid run, Exception failure, CancellationToken ct);

    // Pods and containers that are not a run's, exec'd into by an id of their own: the store's installers and the sign-in terminals.
    private readonly ConcurrentDictionary<Guid, string> _execNames = new();
    // The sign-in terminals open now, which the sweep must not take for leftovers.
    private readonly ConcurrentDictionary<string, byte> _signIns = new(StringComparer.Ordinal);

    // The installers and sign-in terminals ILD has open now, by name: no leftovers of a crash, and what a shutdown puts away.
    internal IReadOnlySet<string> OpenSideEnvironments => _execNames.Values.Concat(_signIns.Keys).ToHashSet(StringComparer.Ordinal);

    /// <summary>What a host's shutdown does about the installers and sign-in terminals still open: <paramref name="remove"/> each by its name.</summary>
    protected Task RemoveOpenSideEnvironmentsAsync(Func<string, Task> remove)
        => Task.WhenAll(OpenSideEnvironments.Select(remove));

    // A chat's command goes to the container every chat shares, an installer's or sign-in's to its own, and a run's to the run's.
    private async Task<IExecStream> OpenExecStreamAsync(
        ExecOwner owner, IReadOnlyList<string> command, IReadOnlyDictionary<string, string>? environment, bool stdin, bool tty, bool asRoot, CancellationToken ct)
    {
        if (owner.Chat)
            return await OpenExecInAsync(await Chat.EnsureAsync(ct), command, environment, stdin, tty, asRoot, ct);
        if (_execNames.TryGetValue(owner.Id, out var other))
            return await OpenExecInAsync(other, command, environment, stdin, tty, asRoot, ct);

        var name = RunEnvironmentName(owner.Id);
        try
        {
            return await OpenExecInAsync(name, command, environment, stdin, tty, asRoot, ct);
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) await RememberEndingAsync(owner.Id, ct);
            bool revived;
            using (BeingMade(owner.Id))
                revived = await ReviveRunAsync(owner.Id, ex, ct);
            if (!revived)
            {
                if (!ct.IsCancellationRequested && !(await ReadRunStateAsync(owner.Id, ct)).Found)
                    throw new RunPodLostException(owner.Id, RunTermination.LostText(Noun));
                throw;
            }
            return await OpenExecInAsync(name, command, environment, stdin, tty, asRoot, ct);
        }
    }

    /// <summary>
    /// Whether the exec transport carries an environment in a field of its own. Where it does not, the environment goes in a file the
    /// command's wrapper sources: the command is part of what the transport records, and no secret may be in it.
    /// </summary>
    protected virtual bool ExecTakesEnvironment => false;

    /// <summary>Whether the run has an environment to exec in.</summary>
    protected abstract Task<bool> RunExistsAsync(ExecOwner owner, CancellationToken ct);

    /// <summary>Check how the host is set up when ILD starts and on every sweep, logging what the operator should fix. Never throws.</summary>
    public virtual Task CheckAsync(CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>A warning about how the host is set up that settings should show the operator; null when there is none or it cannot be told.</summary>
    public virtual Task<string?> WarningAsync(CancellationToken ct = default) => Task.FromResult<string?>(null);

    // -- Lifecycle ---------------------------------------------------------------

    public async Task<RunEnvironment> CreateAsync(RunEnvironmentRequest request, CancellationToken ct = default)
        => (await CreateCoreAsync(request, ct)).Environment;

    private async Task<(RunEnvironment Environment, RunCheckout Checkout)> CreateCoreAsync(RunEnvironmentRequest request, CancellationToken ct, bool recovering = false)
    {
        var owner = request.OwnerId;
        var environment = new RunEnvironment(owner, RunPaths.WorkingDirectory(owner));
        if (await IsRunReadyAsync(owner, ct) && await IsPreparedAsync(owner, ct)) return (environment, RunCheckout.Kept);

        using var making = BeingMade(owner);
        var tools = await ToolsForAsync($"Run {owner}", RunToolDetector.Resolve(request.BasePath), Agents(), request.RepositoryId, ct, agentsZoneAlways: true);
        await RememberEndingAsync(owner, ct);
        var undo = await MakeRunAsync(request, tools, ct);
        try
        {
            return (environment, await PrepareAsync(owner, request, ct));
        }
        catch (Exception ex)
        {
            await undo();
            if (recovering && ex is not OperationCanceledException) throw Unprepared(ex);
            throw;
        }
    }

    private RunEnvironmentUnpreparedException Unprepared(Exception failure)
        => new($"The run's {Noun} could not be prepared, so nothing is run in it until a retry prepares it: {failure.Message}", failure);

    // The runs whose environment is being made or revived now, counted: their pod is missing for a while without being lost.
    private readonly ConcurrentDictionary<Guid, int> _beingMade = new();

    public bool IsBeingMade(Guid run) => _beingMade.GetValueOrDefault(run) > 0;

    private Making BeingMade(Guid run)
    {
        _beingMade.AddOrUpdate(run, 1, (_, count) => count + 1);
        return new Making(_beingMade, run);
    }

    private readonly struct Making(ConcurrentDictionary<Guid, int> counts, Guid run) : IDisposable
    {
        public void Dispose()
        {
            // Removed at zero, unless another one started in between.
            if (counts.AddOrUpdate(run, 0, (_, count) => count - 1) == 0)
                counts.TryRemove(KeyValuePair.Create(run, 0));
        }
    }

    // Exit 0 when the run's preparation finished: its checkout is there and no preparation is marked as under way. Exit 1 when not.
    private const string PreparedScript = $$"""
        [ -e "$1/.git" ] && [ ! -e "$1/../{{RunPaths.PreparingMarker}}" ]
        """;

    // What an earlier preparation left half done goes, and this one is marked as under way. $1 the marker, then what preparing makes.
    private const string BeginPreparationScript = """
        marker=$1; shift
        [ ! -e "$marker" ] || rm -rf -- "$@" || exit 1
        mkdir -p -- "$(dirname -- "$marker")" && : > "$marker"
        """;

    // Whether the run's preparation finished; null when it cannot be told, which counts as neither answer: taken for finished,
    // a half-made checkout is worked in, and taken for unfinished, one with work in it is deleted. Asked twice before giving up.
    private async Task<bool?> ProbePreparedAsync(Guid run, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var probed = await RunScriptAsync(run, PreparedScript, [RunPaths.WorkingDirectory(run)], ct);
                if (probed.ExitCode is 0 or 1) return probed.ExitCode == 0;
                Logger?.LogWarning("The {Noun} of {Owner} gave no answer to whether its preparation finished: {Error}", Noun, run, probed.StdErr.Trim());
            }
            // A pod that is gone is not an unanswered question: it is said as it is.
            catch (Exception ex) when (ex is not (OperationCanceledException or RunPodLostException))
            {
                Logger?.LogWarning(ex, "Could not ask the {Noun} of {Owner} whether its preparation finished", Noun, run);
            }
        }
        return null;
    }

    private async Task<bool> IsPreparedAsync(Guid run, CancellationToken ct)
        => await ProbePreparedAsync(run, ct)
            ?? throw new InvalidOperationException($"could not ask the run's {Noun} whether its preparation finished");

    public async Task DeleteAsync(RunEnvironment environment, CancellationToken ct = default)
    {
        await SyncPreviewDataBackAsync(environment, ct);
        var request = await ReadRunRequestAsync(environment.OwnerId, ct);
        if (!await RemoveRunAsync(environment.OwnerId, ct))
            LogStillThere($"run {environment.OwnerId:N}");
        await DropCheckpointAsync(environment.OwnerId, request, ct);
        ForgetAddedAgents(environment.OwnerId);
        _terminations.TryRemove(environment.OwnerId, out _);
    }

    /// <summary>Whether the run has a pod or container that <see cref="CreateAsync"/> would make no differently: running, and placed as one made now would be.</summary>
    protected abstract Task<bool> IsRunReadyAsync(Guid run, CancellationToken ct);

    /// <summary>
    /// Make the run's pod or container and what it needs (its volume, its network or policy), keeping what an earlier attempt left,
    /// and wait until it is ready. A failure removes what this call made and nothing else: a run a retry reached keeps its checkout.
    /// </summary>
    /// <returns>What removes, without throwing, what this call made, for a run that cannot be made ready to work in.</returns>
    protected abstract Task<Func<Task>> MakeRunAsync(RunEnvironmentRequest request, RunToolEnvironment? tools, CancellationToken ct);

    /// <summary>Remove the run's pod or container and everything that was made for it; false when the pod is still there.</summary>
    protected abstract Task<bool> RemoveRunAsync(Guid run, CancellationToken ct);

    /// <summary>
    /// Remove a sign-in's or an installer's pod or container and what was made for it, whether or not it started; false when the
    /// pod is still there.
    /// </summary>
    protected abstract Task<bool> RemoveSideEnvironmentAsync(string name, CancellationToken ct);

    private async Task<bool> RemoveOrLeaveToSweepAsync(string what, Func<Task<bool>> remove)
    {
        try
        {
            if (await remove()) return true;
            LogStillThere(what);
        }
        catch (Exception ex) when (IsEngineFailure(ex))
        {
            Logger?.LogWarning(ex, "Could not remove {What} from the {Noun} host; the next sweep tries again", what, Noun);
        }
        return false;
    }

    protected void LogStillThere(string what)
        => Logger?.LogWarning("The {Noun} of {What} is still there; what was made for it stays until it is gone and the next sweep tries again", Noun, what);

    // The run's home, with the .local/bin npm install -g writes to. When the run's Node has corepack, its shims go there
    // too, so pnpm and yarn are the versions a project's packageManager pins. A Node without corepack is no failure.
    private const string HomeScript = """
        mkdir -p -- "$1/.local/bin" || exit 1
        if command -v corepack >/dev/null 2>&1; then corepack enable --install-directory "$1/.local/bin" >/dev/null 2>&1 || true; fi
        """;

    /// <summary>What a toolchain installer mounts and runs with: one zone writable, the toolchains read-only when it needs them, and its environment.</summary>
    protected sealed record ToolInstaller(RunToolMount Writable, RunToolMount? ReadOnly, IReadOnlyList<string> Environment);

    /// <summary>
    /// Run <paramref name="work"/> in a short-lived installer of the runner image that mounts only what
    /// <paramref name="installer"/> names, with the network the host gives it, and remove it afterwards. The installer's id
    /// is what <see cref="ExecAsync"/> takes.
    /// </summary>
    private async Task<T> WithToolInstallerAsync<T>(ToolInstaller installer, Func<Guid, Task<T>> work, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        var name = RunNames.Installer(id);
        _execNames[id] = name;
        try
        {
            await StartToolInstallerAsync(name, id, installer, ct);
            return await work(id);
        }
        finally
        {
            _execNames.TryRemove(id, out _);
            await RemoveOrLeaveToSweepAsync(name, () => RemoveSideEnvironmentAsync(name, CancellationToken.None));
        }
    }

    /// <summary>
    /// Make the installer's pod or container under <paramref name="name"/> and wait until it runs: only what
    /// <paramref name="installer"/> names mounted, and a network that reaches only ILD. It carries no run label, so the sweep never takes it for a run's.
    /// </summary>
    protected abstract Task StartToolInstallerAsync(string name, Guid id, ToolInstaller installer, CancellationToken ct);

    /// <summary>Make the zone's storage exist before its installer mounts it (a volume on a container engine).</summary>
    protected virtual Task PrepareToolZoneAsync(RunToolMount zone, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Where the zone is kept, for the log.</summary>
    protected abstract string ToolZoneName(RunToolMount zone);

    private readonly ConcurrentDictionary<string, (RunToolEnvironment Environment, DateTimeOffset At)> _toolZones = new(StringComparer.Ordinal);

    /// <summary>How often the loose specs of the store are looked at again; null for never (<see cref="RunHostOptions.ToolchainsRefreshSetting"/>).</summary>
    protected virtual TimeSpan? ToolRefresh => null;

    /// <summary>Days a version must have been published before a refresh adopts it; 0 for no wait (<see cref="RunHostOptions.ToolchainsMinReleaseAgeSetting"/>).</summary>
    protected virtual int ToolMinReleaseAgeDays => 0;

    /// <summary>How long anything in the store may go unasked for before it is pruned; null when the store is never pruned (<see cref="RunHostOptions.ToolchainsUnusedSetting"/>).</summary>
    protected virtual TimeSpan? ToolUnused => null;

    // What a zone gave is asked for again after this long, so a refresh and a new credential provider reach runs started later, and the
    // stamps pruning reads stay fresh: a day at most, however long the refresh interval is.
    private TimeSpan ToolZoneLife => ToolRefresh is { } refresh && refresh < TimeSpan.FromDays(1) ? refresh : TimeSpan.FromDays(1);

    private bool Known(string key, out RunToolEnvironment environment)
    {
        environment = null!;
        if (!_toolZones.TryGetValue(key, out var entry) || Time.GetUtcNow() - entry.At >= ToolZoneLife) return false;
        environment = entry.Environment;
        return true;
    }
    private readonly SemaphoreSlim _toolsGate = new(1, 1);

    /// <summary>
    /// What a run or chat gets from the store (docs/adr/0035-run-toolchains.md), each zone installed first when it lacks
    /// what is asked: the agents and their Node in the agents' zone, the plan's core tools in the shared toolchain zone,
    /// and every other tool of the plan in the zone of <paramref name="repositoryId"/> alone. With no repository (a chat),
    /// those other tools are not installed. With <paramref name="agentsZoneAlways"/> the agents' zone is there even with no agent,
    /// so that one installed later can be added to what mounts it.
    /// </summary>
    private async Task<RunToolEnvironment> ToolZonesAsync(string label, RunToolPlan plan, IReadOnlyList<RunAgent> agents, Guid? repositoryId, bool agentsZoneAlways, CancellationToken ct)
    {
        RunToolEnvironment? agentZone = null, toolchainZone = null, repositoryZone = null;
        if (agents.Count > 0)
            agentZone = await ToolZoneAsync(label, new RunToolMount(RunToolZone.Agents), RunToolStore.Root, RunToolStore.Arguments([], agents), true, null, ct);
        else if (agentsZoneAlways)
        {
            try
            {
                agentZone = await ToolZoneAsync(label, new RunToolMount(RunToolZone.Agents), RunToolStore.Root, [RunToolStore.AgentNodeArgument], true, null, ct);
            }
            // A run that needs no agent must still start.
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                Logger?.LogWarning(ex, "{Owner} is made without the agents' zone of the toolchain store, so an agent installed later cannot be added to it", label);
            }
        }

        var core = plan.Toolchains;
        if (core.Count > 0)
            toolchainZone = await ToolZoneAsync(label, new RunToolMount(RunToolZone.Toolchains), RunToolStore.ToolchainsRoot, RunToolStore.Arguments(core, []), true, null, ct);

        var others = plan.RepositoryTools;
        if (others.Count > 0)
        {
            if (repositoryId is not { } repository)
                Logger?.LogInformation("{Owner} names {Tools}, which only a run's repository holds; it does not get them", label, string.Join(", ", others));
            else
                repositoryZone = await ToolZoneAsync(label, new RunToolMount(RunToolZone.Repository, repository), RunToolStore.RepositoryFolder(others, plan.IgnoreScripts, toolchainZone?.Installed),
                    RunToolStore.Arguments(others, []), plan.IgnoreScripts, toolchainZone, ct);
        }

        return RunToolEnvironment.Merge(agentZone, toolchainZone, repositoryZone);
    }

    /// <summary>Whether runs and chats mount the toolchain store; where they do not, they have only what the runner image has.</summary>
    protected abstract bool UsesToolStore { get; }

    /// <summary>The agent CLIs a run gets: those ILD has installed, at their versions. Replaced in tests.</summary>
    internal Func<IReadOnlyList<RunAgent>> Agents { get; init; } = () => RunAgent.Installed(ManagedAgentInstall.ResolveDataRoot());

    /// <summary>
    /// What the commands of a run or chat get from the toolchain store for <paramref name="plan"/>, with the agents ILD has
    /// installed, each zone installed into first when it lacks them; null when there is no store. <paramref name="repositoryId"/>
    /// is the run's repository, null for a chat.
    /// </summary>
    private Task<RunToolEnvironment?> ToolsForAsync(string label, RunToolPlan plan, Guid? repositoryId, CancellationToken ct)
        => ToolsForAsync(label, plan, Agents(), repositoryId, ct);

    private async Task<RunToolEnvironment?> ToolsForAsync(string label, RunToolPlan plan, IReadOnlyList<RunAgent> agents, Guid? repositoryId, CancellationToken ct, bool agentsZoneAlways = false)
        => UsesToolStore ? await ToolZonesAsync(label, plan, agents, repositoryId, agentsZoneAlways, ct) : null;

    private string? _agentsNotWarmed;

    /// <summary>
    /// Installs the agents ILD has into the agents' zone ahead of the first run or chat that needs them, which otherwise waits
    /// for it. Cheap when the zone already holds them. A set that failed is not tried again until it changes: the run that
    /// needs it reports the failure. Never throws.
    /// </summary>
    public async Task WarmAgentToolsAsync(CancellationToken ct = default)
    {
        try
        {
            IReadOnlyList<RunAgent> agents = UsesToolStore ? Agents() : [];
            if (agents.Count == 0) return;
            var arguments = RunToolStore.Arguments([], agents);
            var wanted = string.Join('\n', arguments);
            if (wanted == _agentsNotWarmed) return;
            try
            {
                await ToolZoneAsync("ILD", new RunToolMount(RunToolZone.Agents), RunToolStore.Root, arguments, true, null, ct);
                _agentsNotWarmed = null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                _agentsNotWarmed = wanted;
                Logger?.LogWarning(ex, "Could not install the agents into the toolchain store ahead of time; the first run or chat that needs them tries again");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger?.LogWarning(ex, "Could not read which agents ILD has installed");
        }
    }

    private async Task<RunToolEnvironment> ToolZoneAsync(
        string label, RunToolMount zone, string root, IReadOnlyList<string> arguments, bool ignoreScripts, RunToolEnvironment? toolchains, CancellationToken ct)
    {
        var key = string.Join('\n', [zone.Zone.ToString(), zone.RepositoryId.ToString("N"), root, .. arguments]);
        if (Known(key, out var known)) return known;

        await _toolsGate.WaitAsync(ct);
        try
        {
            if (Known(key, out known)) return known;
            await PrepareToolZoneAsync(zone, ct);
            if (toolchains is not null) await PrepareToolZoneAsync(new RunToolMount(RunToolZone.Toolchains), ct);

            Logger?.LogInformation("{Owner} gets {Arguments} from the {Zone} zone of the toolchain store, {Name}",
                label, string.Join(", ", arguments), zone.Zone, ToolZoneName(zone));
            var scope = InstallerScope(zone);
            var installer = new ToolInstaller(
                zone,
                toolchains is null ? null : new RunToolMount(RunToolZone.Toolchains),
                [.. RunToolStore.InstallerEnvironment(root, ignoreScripts, ToolRefresh, ToolMinReleaseAgeDays), .. toolchains?.ForInstaller() ?? [], .. InstallerNetwork(scope)]);
            Refusals?.Begin(scope);
            RunToolEnvironment environment;
            try
            {
                environment = await WithToolInstallerAsync(installer, id => InstallToolsAsync(id, arguments, root, scope, ct), ct);
            }
            finally
            {
                Refusals?.End(scope);
            }
            environment = environment with { Mounts = [zone] };
            Logger?.LogInformation("{Owner} has {Installed}", label, string.Join(", ", environment.Installed));
            _toolZones[key] = (environment, Time.GetUtcNow());
            return environment;
        }
        finally
        {
            _toolsGate.Release();
        }
    }

    /// <summary>Run the store's install script in <paramref name="installer"/> over <paramref name="arguments"/> and return what its output names under <paramref name="root"/>.</summary>
    private async Task<RunToolEnvironment> InstallToolsAsync(Guid installer, IReadOnlyList<string> arguments, string root, string scope, CancellationToken ct)
    {
        // The script goes in on stdin, read whole before it runs: as an argument it would be part of the exec's URL on
        // Kubernetes, which a long script makes too long for the API server (414).
        using var script = new MemoryStream(Encoding.UTF8.GetBytes(RunToolStore.InstallScript));
        var result = await ExecAsync(installer, [.. ScriptFromStdin, .. arguments], script, null, ct);
        if (!result.Success)
        {
            var tail = string.Join('\n', result.StdErr.Trim().Split('\n').TakeLast(15));
            var refused = Refusals?.Refused(scope) ?? [];
            throw new InvalidOperationException($"could not install the run's toolchains ({string.Join(", ", arguments)}) in the toolchain store: {tail}"
                + (refused.Count == 0 ? "" : $"\nthe egress proxy refused {string.Join(", ", refused)}; allow these hosts in the Installers scope of Settings → Network"));
        }
        LogInstallerNotes(result.StdErr);
        foreach (var (spec, from, to) in RunToolStore.ParseRefreshed(result.StdOut))
            Logger?.LogInformation("The toolchain store moved {Spec} from {From} to {To}; runs already started keep {From}", spec, from, to, from);
        return RunToolStore.Parse(result.StdOut, root);
    }

    // What the script says on stderr about itself ("ild: …": a check that could not be made, a prune that waits) is for the log.
    private void LogInstallerNotes(string stderr)
    {
        foreach (var line in stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (line.StartsWith("ild: ", StringComparison.Ordinal))
                Logger?.LogWarning("Toolchain store: {Note}", line[5..]);
    }

    // -- Pruning the store -------------------------------------------------------

    /// <summary>Whether the sweep prunes the store: runs use it and pruning is not switched off.</summary>
    public bool PrunesToolStore => UsesToolStore && ToolUnused is not null;

    /// <summary>The store paths in the environment of every run, chat, sign-in and installer of any ILD on this engine or namespace: what pruning must leave. Throws when the host cannot list them.</summary>
    protected abstract Task<IReadOnlyList<string>> ActiveToolPathsAsync(CancellationToken ct);

    /// <summary>Whether every repository's zone is a folder of one claim, which one installer can mount whole (Kubernetes), rather than a volume each.</summary>
    protected virtual bool RepositoryZonesAreOneMount => false;

    /// <summary>The repositories that have a zone of their own, where each is a volume of its own.</summary>
    protected virtual Task<IReadOnlyList<Guid>> ListRepositoryZonesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<Guid>>([]);

    /// <summary>The repositories whose zone a container or pod mounts now, of any ILD: their zones are not removed, whatever this ILD's repositories are. Throws when the host cannot list them.</summary>
    protected virtual Task<IReadOnlySet<Guid>> RepositoriesInUseAsync(CancellationToken ct) => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>());

    /// <summary>Delete the emptied zone of a repository ILD no longer has; one a container still mounts is left.</summary>
    protected virtual Task DeleteRepositoryZoneAsync(Guid repository, CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// Removes from the store what no manifest and no active run names any more, what nothing has asked for in the unused period,
    /// the install caches, and the zones of repositories not in <paramref name="repositories"/>. Each zone is pruned by an installer
    /// that mounts only it. Nothing is pruned when the paths in use cannot be listed. Never throws.
    /// </summary>
    public async Task PruneToolStoreAsync(IReadOnlySet<Guid> repositories, CancellationToken ct = default)
    {
        if (!PrunesToolStore) return;
        IReadOnlyList<string> keep;
        try
        {
            keep = [.. await ActiveToolPathsAsync(ct), .. ChatPathsInUse(), .. AddedAgentPaths()];
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            Logger?.LogWarning(ex, "Could not list what runs use of the toolchain store, so it is not pruned now");
            return;
        }

        var days = (int)Math.Ceiling(ToolUnused!.Value.TotalDays);
        var removed = new List<RunToolStore.Pruned>();
        async Task<RunToolStore.PruneOutput?> PruneAsync(RunToolMount zone, string root, IReadOnlyList<string> arguments)
        {
            try
            {
                var output = await PruneZoneAsync(zone, root, arguments, keep, ct);
                removed.AddRange(output.Removed);
                return output;
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                Logger?.LogWarning(ex, "Could not prune the {Zone} zone of the toolchain store, {Name}; the next pass tries again", zone.Zone, ToolZoneName(zone));
                return null;
            }
        }

        await PruneAsync(new RunToolMount(RunToolZone.Agents), RunToolStore.Root, RunToolStore.PruneArguments("", days));
        await PruneAsync(new RunToolMount(RunToolZone.Toolchains), RunToolStore.ToolchainsRoot, RunToolStore.PruneArguments("", days));

        // A repository ILD has, or whose zone a container or pod mounts, is never an orphan; where that cannot be told, no zone is removed.
        IReadOnlySet<Guid> live;
        try
        {
            live = new HashSet<Guid>(repositories.Concat(await RepositoriesInUseAsync(ct)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            Logger?.LogWarning(ex, "Could not list the repositories' zones that runs mount; the repositories' zones of the toolchain store are not pruned now");
            return;
        }

        IReadOnlyList<Guid> zones;
        if (RepositoryZonesAreOneMount)
        {
            // One installer over every zone removes the orphans and says which remain; each of those is pruned through a mount of its own, as a run has it.
            var all = await PruneAsync(new RunToolMount(RunToolZone.Repositories), RunToolStore.RepositoryToolsRoot, RunToolStore.PruneArguments("zones", days, live));
            zones = all?.Present ?? [];
        }
        else
        {
            try
            {
                zones = await ListRepositoryZonesAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                Logger?.LogWarning(ex, "Could not list the repositories' zones of the toolchain store; they are not pruned now");
                zones = [];
            }
        }

        foreach (var repository in zones)
        {
            var zone = new RunToolMount(RunToolZone.Repository, repository);
            if (live.Contains(repository))
                await PruneAsync(zone, RunToolStore.RepositoryToolsRoot, RunToolStore.PruneArguments("folders", days));
            else if (!RepositoryZonesAreOneMount && await PruneAsync(zone, RunToolStore.RepositoryToolsRoot, RunToolStore.PruneArguments("orphan", days)) is { } orphan
                && orphan.Removed.Any(p => p.EmptiedZone))
            {
                try
                {
                    await DeleteRepositoryZoneAsync(repository, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                {
                    Logger?.LogWarning(ex, "Could not delete the emptied toolchain store zone of repository {Repository}; the next pass tries again", repository);
                }
            }
        }

        if (removed.Count > 0)
            Logger?.LogInformation("Pruned the toolchain store: removed {Count} items, {Size}", removed.Count, RunTermination.FormatBytes(removed.Sum(r => r.Bytes)));
    }

    private async Task<RunToolStore.PruneOutput> PruneZoneAsync(
        RunToolMount zone, string root, IReadOnlyList<string> arguments, IReadOnlyList<string> keep, CancellationToken ct)
    {
        await PrepareToolZoneAsync(zone, ct);
        // Nothing to download, so no egress proxy: the installer's network reaches only ILD.
        var installer = new ToolInstaller(zone, null, RunToolStore.InstallerEnvironment(root, true));
        return await WithToolInstallerAsync(installer, async id =>
        {
            using var script = new MemoryStream(Encoding.UTF8.GetBytes(RunToolStore.PruneScript(keep)));
            var result = await ExecAsync(id, [.. ScriptFromStdin, .. arguments], script, null, ct);
            if (!result.Success)
                throw new InvalidOperationException($"the prune of the toolchain store failed: {string.Join('\n', result.StdErr.Trim().Split('\n').TakeLast(15))}");
            LogInstallerNotes(result.StdErr);
            var pruned = RunToolStore.ParsePruned(result.StdOut);
            foreach (var item in pruned)
                Logger?.LogInformation("Removed {Path} from the toolchain store ({Size})", item.Path, RunTermination.FormatBytes(item.Bytes));
            return new RunToolStore.PruneOutput(pruned, RunToolStore.ParsePresent(result.StdOut));
        }, ct);
    }

    /// <summary>Tries, from inside the environment and without the proxy, to connect out; true when it connected.</summary>
    private async Task<bool?> ConnectDirectlyAsync(ExecOwner owner, string host, int port, CancellationToken ct)
    {
        // Absolute paths, under the fixed PATH and empty environment of IldScript: nothing in the run's own PATH can answer for the probe.
        var result = await RunScriptAsync(owner, "/usr/bin/timeout 3 /bin/bash -c 'exec 3<>\"/dev/tcp/$1/$2\"' probe \"$1\" \"$2\" 2>/dev/null; echo $?",
            [host, port.ToString(System.Globalization.CultureInfo.InvariantCulture)], ct);
        if (!result.Success) return null;
        return result.StdOut.Trim() switch { "0" => true, "1" or "124" => false, _ => null };
    }

    /// <summary>
    /// Probes the chat container, which runs have no part in and which the probe of a run therefore never covers. Taken under the route
    /// gate and skipped while a chat command in mode Off has the direct route open, since that connection would be no escape.
    /// </summary>
    private Task ProbeChatAsync(ExecOwner owner, ILD.Core.Services.Implementations.Network.NetworkEnforcementProbe probe)
        => probe.ProbeAsync((host, port, token) => Routes.WhileChatRouteClosedAsync(owner, t => ConnectDirectlyAsync(owner, host, port, t), token),
            CancellationToken.None, ILD.Core.Services.Implementations.Network.NetworkEnforcementProbe.ChatScope);

    /// <summary>Make the environment ready to work in: the run's home and the code the base repository has.</summary>
    private async Task<RunCheckout> PrepareAsync(Guid owner, RunEnvironmentRequest request, CancellationToken ct)
    {
        if (Probe is { } probe) _ = probe.ProbeAsync((host, port, token) => ConnectDirectlyAsync(owner, host, port, token));
        var home = await ExecAsync(owner, ["/bin/bash", "-c", HomeScript, "bash", RunPaths.HomeDirectory(owner)], null, null, ct);
        if (!home.Success)
            throw new InvalidOperationException($"could not make the run's home in its {Noun}: {home.StdErr.Trim()}");
        // A retry reaches an environment that already holds the run's checkout, with commits the bundle does not have:
        // cloning into it would fail and checking the branch out again would throw those commits away.
        var workingDirectory = RunPaths.WorkingDirectory(owner);
        var finished = await IsPreparedAsync(owner, ct);
        var marker = $"{RunPaths.RunRoot(owner)}/{RunPaths.PreparingMarker}";
        if (!finished)
        {
            var begun = await RunScriptAsync(owner, BeginPreparationScript, [marker, workingDirectory, RunPaths.PreviewData(owner)], ct);
            if (!begun.Success)
                throw new InvalidOperationException($"could not start preparing the run's {Noun}: {begun.StdErr.Trim()}");
        }
        if (request.KeepPreviewData)
            await FillPreviewDataAsync(owner, request.RepositoryId, ct);
        if (finished) return RunCheckout.Kept;

        var checkout = await PopulateAsync(owner, request, workingDirectory, ct);
        var ended = await RunScriptAsync(owner, "rm -f -- \"$1\"", [marker], ct);
        if (!ended.Success)
            throw new InvalidOperationException($"could not finish preparing the run's {Noun}: {ended.StdErr.Trim()}");
        return checkout;
    }

    // The base repository's branches come in as a bundle, the same way a bundle from the mirror does: the run holds
    // only what the bundle carries, and its origin is the remote.
    private async Task<RunCheckout> PopulateAsync(Guid owner, RunEnvironmentRequest request, string workingDirectory, CancellationToken ct)
    {
        // The bundle and its directory are gone before the checkout runs.
        using (var bundleFile = PrivateTempFile.Create("ild-run-"))
        {
            await using (var sink = bundleFile.OpenWrite())
            {
                var created = await runner.RunAsync(
                    "git", ["-C", request.BasePath, "bundle", "create", "--quiet", "-", $"--exclude={CheckpointRefs}", "--all"], "/", ct, null,
                    new ProcessRunOptions(StandardOutputTo: sink));
                if (!created.Success)
                    throw new InvalidOperationException($"could not bundle {request.BasePath} for the run's {Noun}: {created.StdErr.Trim()}");
            }

            var origin = await runner.RunAsync("git", ["-C", request.BasePath, "config", "--get", "remote.origin.url"], "/", ct);
            var originUrl = origin.Success ? RepositoryManager.WithoutUserInfo(origin.StdOut.Trim()) : request.BasePath;

            await using var bundle = bundleFile.OpenRead();
            var pushed = await PushBundleAsync(workingDirectory, originUrl, bundle, ct);
            if (!pushed.Success)
                throw new InvalidOperationException($"could not put the code in the run's {Noun}: {pushed.StdErr.Trim()}");
        }

        var checkout = await RunScriptAsync(
            owner,
            """
            cd -- "$1" || exit 1
            if git rev-parse --verify --quiet "refs/remotes/origin/$2^{commit}" >/dev/null; then
                git checkout --quiet -B "$2" "origin/$2"
            else
                git checkout --quiet -b "$2"
            fi
            """,
            [workingDirectory, request.BranchName], ct);
        if (!checkout.Success)
            throw new InvalidOperationException($"could not check out {request.BranchName} in the run's {Noun}: {checkout.StdErr.Trim()}");
        return await RestoreCheckpointAsync(owner, request, workingDirectory, ct) ? RunCheckout.RestoredFromCheckpoint : RunCheckout.Fresh;
    }

    // -- Checkpoints -------------------------------------------------------------
    // A hidden ref in ILD's base repository, never a branch: nothing reaches the remote, and what .gitignore keeps out stays in the pod.

    private static string CheckpointRef(Guid run) => $"refs/ild/runs/{run:N}";

    // Left out of what a new run is given: one run's uncommitted work is not another's.
    private const string CheckpointRefs = "refs/ild/runs/*";

    private async Task DropCheckpointAsync(Guid run, RunEnvironmentRequest? request, CancellationToken ct)
    {
        if (request is not null)
            await runner.RunAsync("git", ["-C", request.BasePath, "update-ref", "-d", CheckpointRef(run)], "/", ct);
    }

    internal const string CheckpointScript = $$"""
        cd -- "$1" || exit 1
        [ ! -e "../{{RunPaths.PreparingMarker}}" ] || { echo "the run's environment is not fully prepared" >&2; exit 1; }
        d=$(mktemp -d) || exit 1
        trap 'rm -rf -- "$d"' EXIT
        cp -- "$(git rev-parse --git-path index)" "$d/index" 2>/dev/null || GIT_INDEX_FILE="$d/index" git read-tree HEAD || exit 1
        GIT_INDEX_FILE="$d/index" git add -A || exit 1
        tree=$(GIT_INDEX_FILE="$d/index" git write-tree) || exit 1
        commit=$(git -c user.name=ILD -c user.email=ild@localhost commit-tree "$tree" -p HEAD -m "ILD checkpoint") || exit 1
        git update-ref refs/ild/checkpoint "$commit" || exit 1
        git bundle create --quiet - refs/ild/checkpoint --not --remotes=origin
        """;

    internal const string RestoreScript = """
        d=$(mktemp -d) || exit 1
        trap 'rm -rf -- "$d"' EXIT
        cat > "$d/in.bundle" || exit 1
        cd -- "$1" || exit 1
        git fetch --quiet --no-tags --no-write-fetch-head -- "$d/in.bundle" "+$3:refs/ild/checkpoint" || exit 1
        parent=$(git rev-parse --verify --quiet "refs/ild/checkpoint^") || exit 1
        git checkout --quiet -B "$2" "$parent" || exit 1
        git read-tree --reset -u refs/ild/checkpoint || exit 1
        git reset --quiet "$parent"
        """;

    /// <summary>
    /// What a run's worktree is kept as outside its pod: the checkpoint is read out of the pod and put in ILD's base repository. Best effort and
    /// never throws: null when there is no record of the base repository to keep it in or no pod to read it from, false when git refuses.
    /// </summary>
    public async Task<bool?> CheckpointAsync(Guid run, CancellationToken ct = default)
    {
        try
        {
            if (await ReadRunRequestAsync(run, ct) is not { } request || !(await ReadRunStateAsync(run, ct)).Found) return null;
            using var bundleFile = PrivateTempFile.Create("ild-checkpoint-");
            await using (var sink = bundleFile.OpenWrite())
            {
                var made = await ExecAsync(run, IldScript("/bin/bash", CheckpointScript, RunPaths.WorkingDirectory(run)), null, sink, ct);
                if (!made.Success)
                {
                    Logger?.LogWarning("Could not checkpoint the worktree of run {Run}: {Error}", run, made.StdErr.Trim());
                    return false;
                }
            }
            var fetched = await runner.RunAsync(
                "git", ["-C", request.BasePath, "fetch", "--quiet", "--no-tags", "--no-write-fetch-head", "--", bundleFile.Path, $"+refs/ild/checkpoint:{CheckpointRef(run)}"], "/", ct);
            if (!fetched.Success)
                Logger?.LogWarning("Could not keep the checkpoint of run {Run} in {Base}: {Error}", run, request.BasePath, fetched.StdErr.Trim());
            return fetched.Success;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger?.LogWarning(ex, "Could not checkpoint the worktree of run {Run}", run);
            return false;
        }
    }

    private async Task<bool> RestoreCheckpointAsync(Guid owner, RunEnvironmentRequest request, string workingDirectory, CancellationToken ct)
    {
        var has = await runner.RunAsync("git", ["-C", request.BasePath, "rev-parse", "--verify", "--quiet", CheckpointRef(owner)], "/", ct);
        // 1 is git saying there is no such ref; anything else is not knowing, and going on would overwrite a checkpoint there is.
        if (has.ExitCode == 1) return false;
        if (!has.Success)
            throw new InvalidOperationException($"could not look for the run's checkpoint in {request.BasePath}: {has.StdErr.Trim()}");
        using var bundleFile = PrivateTempFile.Create("ild-restore-");
        await using (var sink = bundleFile.OpenWrite())
        {
            var created = await runner.RunAsync(
                "git", ["-C", request.BasePath, "bundle", "create", "--quiet", "-", CheckpointRef(owner)], "/", ct, null,
                new ProcessRunOptions(StandardOutputTo: sink));
            if (!created.Success)
                throw new InvalidOperationException($"could not read the run's checkpoint from {request.BasePath}: {created.StdErr.Trim()}");
        }
        await using var bundle = bundleFile.OpenRead();
        var restored = await ExecAsync(owner, IldScript("/bin/bash", RestoreScript, workingDirectory, request.BranchName, CheckpointRef(owner)), bundle, null, ct);
        if (!restored.Success)
            throw new InvalidOperationException($"could not put the run's checkpoint back, which is kept: {restored.StdErr.Trim()}");
        return true;
    }

    /// <summary>
    /// The request the run's pod or container was made from, kept with it so a pod that is gone can be made again; null when the host
    /// keeps none (a run made before this, or a host that cannot).
    /// </summary>
    protected virtual Task<RunEnvironmentRequest?> ReadRunRequestAsync(Guid run, CancellationToken ct) => Task.FromResult<RunEnvironmentRequest?>(null);

    /// <summary>How a run's worktree came to be when its environment was made.</summary>
    protected enum RunCheckout
    {
        /// <summary>It was already there: the run's volume survived, with every commit and edit on it.</summary>
        Kept,
        /// <summary>It was put back from the checkpoint kept outside the pod: commits and the edits of the last checkpoint.</summary>
        RestoredFromCheckpoint,
        /// <summary>It was checked out again from the base repository: what the run had done and not pushed is lost.</summary>
        Fresh,
    }

    /// <summary>
    /// What the host kept of the run's branch, moved to <paramref name="newName"/> after the run's own branch was renamed. A container
    /// keeps no request, so there is nothing to do; the checkpoint ref is keyed by the run, not its branch.
    /// </summary>
    public virtual Task RenameBranchAsync(Guid run, string newName, CancellationToken ct = default) => Task.CompletedTask;

    public async Task<string?> RecoverAsync(Guid run, CancellationToken ct = default)
    {
        var found = (await ReadRunStateAsync(run, ct)).Found;
        if (await ReadRunRequestAsync(run, ct) is not { } request || found && await ProbePreparedAsync(run, ct) == true) return null;
        using var making = BeingMade(run);
        // As the start of a run does: the base repository is held while its branches are bundled into the new checkout.
        using var held = await BaseRepoClone.LockAsync(request.RepositoryId, ct);
        found = (await ReadRunStateAsync(run, ct)).Found;
        RunCheckout checkout;
        try
        {
            if (found && await IsPreparedAsync(run, ct)) return null;
            (_, checkout) = await CreateCoreAsync(request, ct, recovering: true);
        }
        // With no pod at all, a failure to make one is left to the command that finds none.
        catch (Exception ex) when (found && ex is not (OperationCanceledException or RunEnvironmentUnpreparedException))
        {
            throw Unprepared(ex);
        }
        var recovered = checkout switch
        {
            RunCheckout.Kept => "its worktree was on the volume that survived, so its commits and uncommitted edits are back",
            RunCheckout.RestoredFromCheckpoint => "its volume was gone too; the worktree was restored from the last checkpoint (commits and edits up to it), and what the run did after it is lost",
            _ => "its volume was gone too and no checkpoint was kept; the worktree was checked out again from the base repository, and commits and edits the run had not pushed are lost",
        };
        if (!found) return $"The run {Noun} no longer existed and was made again: {recovered}.";
        var from = checkout == RunCheckout.RestoredFromCheckpoint
            ? "the worktree was restored from the last checkpoint (commits and edits up to it)"
            : "the worktree was checked out from the base repository";
        return $"The run {Noun} had not been fully prepared and was prepared again: {from}.";
    }

    // -- Commands ----------------------------------------------------------------

    public async Task<IRunProcess> StartCommandAsync(RunCommand command, CancellationToken ct = default)
    {
        var holder = await RunHolders.ForCommandAsync(command, HostsChats, routed: false, Kind.ToString().ToLowerInvariant(), HeldOwnerAsync, ct);
        if (holder.IsOwnDisk) throw new InvalidOperationException($"a command for a {Noun} needs the run it belongs to");
        return await StartResolvedAsync(command, holder, ct);
    }

    /// <summary>Starts <paramref name="command"/> in <paramref name="holder"/>, which <see cref="RunHolders.ForCommandAsync"/> resolved for it.</summary>
    internal async Task<IRunProcess> StartResolvedAsync(RunCommand command, RunHolder holder, CancellationToken ct)
    {
        var owner = holder.ToExecOwner();
        var psi = command.Start;
        await using var launch = await PrepareLaunchAsync(command, owner, onProxied: () =>
        {
            if (owner.Chat && Probe is { } probe && !probe.Probed(ILD.Core.Services.Implementations.Network.NetworkEnforcementProbe.ChatScope))
                _ = ProbeChatAsync(owner, probe);
        }, ct);
        var (hold, readOnce) = (launch.Hold, launch.ReadOnce);

        var directory = string.IsNullOrEmpty(psi.WorkingDirectory) ? RunPaths.WorkingDirectory(owner.Id) : psi.WorkingDirectory;
        // Only a command started for the run itself is one KillAllAsync ends; a preview service, which has no owner, outlives a retry.
        // A process launched in mode Off is told by its name.
        var id = $"{(command.OwnerId != Guid.Empty ? command.OwnerId.ToString("N") : UnownedGroup(command.RunIn))}/{(hold is not null ? OffPrefix : "")}{Guid.NewGuid():N}";
        var (execEnvironment, envFile) = await DeliverEnvironmentAsync(owner, id, launch.Environment, ct);
        var wrapped = new List<string> { "/bin/sh", "-c", CommandWrapper, "sh", directory, id, envFile, launch.PathPrefix, launch.FileName };
        wrapped.AddRange(launch.Arguments);
        var exec = await OpenExecOrRemoveFileAsync(owner, wrapped, execEnvironment, envFile, stdin: psi.RedirectStandardInput, tty: false, ct);
        var process = new ExecRunProcess(exec, Noun, id, psi.RedirectStandardInput, (commandId, token) => KillCommandAsync(owner, commandId, token),
            readOnce.Count == 0 ? null : () => RemoveStagedAsync(owner, readOnce),
            owner.Chat ? null : (since, ct) => GetTerminationAsync(owner.Id, since, ct),
            hold is null ? null : () =>
            {
                try { hold.Dispose(); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { Logger?.LogWarning(ex, "A launch's direct route could not be released in the run's {Noun}", Noun); }
            });
        launch.HandOver();
        return process;
    }

    // The direct route first, so the launch never runs a moment without it; a proxied launch is where a route that no process
    // of mode Off needs any more is taken away. The process owns the count once it runs.
    private async Task<RouteHold?> TakeRouteAsync(ExecOwner owner, ILD.Data.Enums.NetworkMode mode, CancellationToken ct)
    {
        if (mode == ILD.Data.Enums.NetworkMode.Off) return await Routes.OpenForProcessAsync(owner, ct);
        await Routes.CloseIfUnusedAsync(owner, ct);
        return null;
    }

    private async Task<PreparedLaunch> PrepareLaunchAsync(RunCommand command, ExecOwner owner, Action? onProxied, CancellationToken ct)
    {
        var launch = new PreparedLaunch(this, owner, await TakeRouteAsync(owner, command.NetworkMode, ct));
        try
        {
            if (launch.Hold is null) onProxied?.Invoke();
            var psi = command.Start;
            await SyncForwardsAsync(owner, ct);
            var merged = await EnvironmentForAsync(command, owner, ct);
            launch.FileName = command.AsAgent && Path.IsPathRooted(psi.FileName) ? Path.GetFileName(psi.FileName) : psi.FileName;
            (launch.Arguments, launch.Environment, launch.ReadOnce, launch.PathPrefix) = await StageAgentFilesAsync(owner, command, psi.ArgumentList.ToList(), merged, ct);
            if (command.AsAgent && !owner.Chat) launch.PathPrefix = WithAddedAgents(launch.PathPrefix, owner.Id);
            return launch;
        }
        catch
        {
            await launch.DisposeAsync();
            throw;
        }
    }

    // Owns the route and the read-once files until the process or terminal that was started takes them over.
    private sealed class PreparedLaunch(ExecRunHost host, ExecOwner owner, RouteHold? hold) : IAsyncDisposable
    {
        private bool _handedOver;

        public RouteHold? Hold => hold;
        public string FileName { get; set; } = "";
        public List<string> Arguments { get; set; } = [];
        public Dictionary<string, string> Environment { get; set; } = [];
        public IReadOnlyList<string> ReadOnce { get; set; } = [];
        public string PathPrefix { get; set; } = "";

        public void HandOver() => _handedOver = true;

        public async ValueTask DisposeAsync()
        {
            if (_handedOver) return;
            await host.RemoveStagedAsync(owner, ReadOnce);
            hold?.Dispose();
        }
    }

    // A cleanup on a pod that does not answer must not hold up what ended.
    internal TimeSpan CleanupLimit { get; init; } = TimeSpan.FromSeconds(10);

    private async Task RemoveStagedAsync(ExecOwner owner, IReadOnlyList<string> staged)
    {
        if (staged.Count == 0) return;
        using var limit = new CancellationTokenSource(CleanupLimit);
        try { await RunScriptAsync(owner, "rm -f -- \"$@\"", staged, limit.Token); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Logger?.LogWarning(ex, "A launch's files could not be removed from the run's {Noun}", Noun); }
    }

    // -- The direct route (network mode Off) ---------------------------------------

    /// <summary>What the name of a process launched in network mode Off starts with, after its owner's directory in the run's process directory; kill-by-id reads it, the route never does.</summary>
    internal const string OffPrefix = "off-";

    /// <summary>What the host does for a route that does not go through ILD's egress proxy (network mode Off).</summary>
    protected abstract IDirectRouteEngine DirectRouteEngine { get; }

    private DirectRoutes? _routes;

    private DirectRoutes Routes => LazyInitializer.EnsureInitialized(ref _routes, () => new DirectRoutes(DirectRouteEngine, ct => Chat.EnsureAsync(ct)))!;

    /// <summary>The runs and the chat container that have a direct route now.</summary>
    public Task<IReadOnlyList<DirectRoute>> DirectRoutesAsync(CancellationToken ct = default) => Routes.ListAsync(ct);

    /// <summary>
    /// The environment of a command in the run, merged by <see cref="CommandEnvironment"/>. The run's own defaults are nothing (its
    /// pod or container has its environment), or for a chat its toolchains. The host owns the home and the proxy, which in a proxied
    /// mode the run's network reaches only ILD through: a Cmd node or a preview needs it as much as an agent does. One in network mode Off has the
    /// direct route (<see cref="IDirectRouteEngine.OpenAsync"/>) and no proxy, as ADR-0019 says: tools that ignore the proxy variables or are not HTTP work as they
    /// would on the machine itself. A caller's npm prefix is dropped: a run's own was set when its container was made, and a chat, which shares one, gets its own in its home.
    /// </summary>
    private async Task<CommandEnvironment> EnvironmentForAsync(RunCommand command, ExecOwner owner, CancellationToken ct)
    {
        var defaults = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (owner.Chat)
            foreach (var line in await ChatEnvironmentAsync(owner.Id, ct))
                defaults[line[..line.IndexOf('=')]] = line[(line.IndexOf('=') + 1)..];

        var hostOwned = HostOwnedEnvironment(owner, command.NetworkMode, command.ProviderId);
        var merged = CommandEnvironment.Merge(defaults, command.Environment, hostOwned);
        return merged with { Variables = ThroughIld(merged.Variables, hostOwned.Keys) };
    }

    private Dictionary<string, string?> HostOwnedEnvironment(ExecOwner owner, ILD.Data.Enums.NetworkMode mode, Guid? providerId)
    {
        var hostOwned = new Dictionary<string, string?>(StringComparer.Ordinal) { ["HOME"] = owner.Home, ["NPM_CONFIG_PREFIX"] = owner.Chat ? $"{owner.Home}/.local" : null };
        if (mode != ILD.Data.Enums.NetworkMode.Off && new ILD.Core.Services.Implementations.Network.EgressProxyOptions(EgressProxyPort > 0, EgressProxyPort).ClientUrl(Credentials, new ILD.Core.Services.Implementations.Network.LaunchScope(owner.Chat ? ILD.Core.Services.Implementations.Network.LaunchKind.Chat : ILD.Core.Services.Implementations.Network.LaunchKind.Run, owner.Id, providerId)) is { } proxy)
            foreach (var (name, value) in AgentIsolation.EgressProxyEnvironment(proxy))
                hostOwned[name] = value;
        return hostOwned;
    }

    // ILD is on the run's own network: its address is the one the run reaches it at, and the gateway and the MCP endpoint go direct, not through the proxy.
    private Dictionary<string, string> ThroughIld(IReadOnlyDictionary<string, string> variables, IEnumerable<string> hostOwned)
    {
        var ild = new Uri(IldUrl).Host;
        var result = variables.ToDictionary(e => e.Key, e => ThroughIldHost(e.Value, ild), StringComparer.Ordinal);
        foreach (var name in new[] { "NO_PROXY", "no_proxy" })
            if (result.TryGetValue(name, out var noProxy) && hostOwned.Contains(name))
                result[name] = $"{noProxy},{ild}";
        return result;
    }

    /// <summary>
    /// Where the environment of a command goes: the exec's own field when the transport has one, otherwise a file in the run that only its owner
    /// can read, which the command's wrapper sources and removes before it runs the command, so the command's stdin and a terminal are untouched.
    /// </summary>
    private async Task<(IReadOnlyDictionary<string, string>? Exec, string File)> DeliverEnvironmentAsync(
        ExecOwner owner, string name, IReadOnlyDictionary<string, string> variables, CancellationToken ct)
    {
        if (variables.Count == 0) return (null, "");
        if (ExecTakesEnvironment) return (variables, "");

        var path = $"{RunPaths.ProcessDirectory}/{name}.env";
        using var content = new MemoryStream(Encoding.UTF8.GetBytes(CommandEnvironment.ShellExports(variables)));
        var written = await ExecAsync(owner, IldScript("/bin/sh", WriteEnvironmentFileScript, path), content, null, ct);
        if (!written.Success)
            throw new IOException($"could not write the command's environment in the run's {Noun}: {written.StdErr.Trim()}");
        return (null, path);
    }

    // The file is the command's wrapper's to remove; a command that never started leaves it.
    private async Task<IExecStream> OpenExecOrRemoveFileAsync(
        ExecOwner owner, IReadOnlyList<string> command, IReadOnlyDictionary<string, string>? environment, string envFile, bool stdin, bool tty, CancellationToken ct)
    {
        try
        {
            return await OpenExecAsync(owner, command, environment, stdin, tty, ct);
        }
        catch
        {
            if (envFile.Length > 0)
            {
                using var limit = new CancellationTokenSource(CleanupLimit);
                try { await RunScriptAsync(owner, "rm -f -- \"$1\"", [envFile], limit.Token); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { Logger?.LogWarning(ex, "A command's environment file could not be removed from the run's {Noun}", Noun); }
            }
            throw;
        }
    }

    /// <summary>The name an installer is known by to the egress proxy and the Network Log: its zone, which a repository's is followed by its id.</summary>
    private static string InstallerScope(RunToolMount zone) => zone.Zone switch
    {
        RunToolZone.Agents => "agents",
        RunToolZone.Toolchains => "toolchains",
        _ => $"repo-{zone.RepositoryId:N}",
    };

    /// <summary>
    /// What points an installer's downloads at the egress proxy under the installers' scope: its network reaches only ILD, so
    /// there is no other way out. Nothing is installed without a proxy to go through.
    /// </summary>
    private IEnumerable<string> InstallerNetwork(string scope)
    {
        if (new ILD.Core.Services.Implementations.Network.EgressProxyOptions(EgressProxyPort > 0, EgressProxyPort).InstallerUrl(Credentials, scope) is not { } proxy)
            throw new InvalidOperationException(
                $"could not install the run's toolchains: the egress proxy is not enabled ({AgentIsolation.EgressProxyPortEnvVar} is unset), and a toolchain installer's network reaches only through it");
        var ild = new Uri(IldUrl).Host;
        return AgentIsolation.EgressProxyEnvironment(proxy).Select(e => $"{e.Key}={ThroughIldHost(e.Value, ild)}");
    }

    // The proxy ILD points a launch at listens on ILD's loopback; a run reaches it at ILD's address.
    private string ThroughIldHost(string value, string ildHost)
        => EgressProxyPort > 0
            ? value.Replace($"{IPAddress.Loopback}:{EgressProxyPort}", $"{ildHost}:{EgressProxyPort}", StringComparison.Ordinal)
            : value;

    // The files an adapter wrote for a launch to read (MCP configs, package feed settings, an agent extension) sit in a
    // directory of ILD's that a run cannot see; exactly the declared ones go to memory in it and the launch is pointed
    // at the copies. Text is never searched for paths: a prompt can say anything. A directory of executables on the
    // launch's PATH (the check shim's) is pointed at its copy the same way.
    private async Task<(List<string> Arguments, Dictionary<string, string> Environment, IReadOnlyList<string> ReadOnce, string PathPrefix)> StageAgentFilesAsync(
        ExecOwner owner, RunCommand command, List<string> arguments, CommandEnvironment merged, CancellationToken ct)
    {
        var environment = merged.Variables;
        (List<string>, Dictionary<string, string>, IReadOnlyList<string>, string) Unstaged()
            => (arguments, environment.ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal), [], merged.PathPrefix);

        if (command.Files.Count == 0) return Unstaged();
        string root;
        try { root = Path.GetFullPath(AgentReadRoot()); }
        catch (InvalidOperationException) { return Unstaged(); }

        var staged = new Dictionary<string, string>(StringComparer.Ordinal);
        var executables = new HashSet<string>(StringComparer.Ordinal);
        var directories = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var declared in command.Files)
        {
            var local = Path.GetFullPath(declared);
            if (!RunHolders.IsStageable(root, local, owner.Id) || !File.Exists(local))
            {
                Logger?.LogWarning("Not staging {Path} into the run: it is not a file this launch wrote in the agent read root", declared);
                continue;
            }
            var relative = Path.GetRelativePath(root, local);
            staged[declared] = RunPaths.AgentReadDirectory + "/" + relative.Replace(Path.DirectorySeparatorChar, '/');
            if (local != declared) staged[local] = staged[declared];
            if (command.FilesExecutable.Any(e => Path.GetFullPath(e) == local))
            {
                executables.Add(local);
                directories[Path.GetDirectoryName(local)!] = Path.GetDirectoryName(staged[declared])!;
            }
        }

        string Rewrite(string text)
        {
            foreach (var (local, remote) in staged.OrderByDescending(e => e.Key.Length))
                text = text.Replace(local, remote, StringComparison.Ordinal);
            return text;
        }

        string RewritePath(string path)
            => string.Join(Path.PathSeparator, path.Split(Path.PathSeparator).Select(entry => directories.GetValueOrDefault(entry, entry)));

        var rewrittenArguments = arguments.Select(Rewrite).ToList();
        var rewrittenEnvironment = environment.ToDictionary(e => e.Key, e => e.Key == "PATH" ? RewritePath(Rewrite(e.Value)) : Rewrite(e.Value), StringComparer.Ordinal);
        var readOnce = command.FilesReadOnce.Where(staged.ContainsKey).Select(file => staged[file]).Distinct(StringComparer.Ordinal).ToList();
        foreach (var (local, remote) in staged.DistinctBy(e => e.Value))
        {
            try
            {
                await using var content = File.OpenRead(local);
                await WriteFileInRunAsync(owner, remote, content, readOnly: true, ct, executable: executables.Contains(Path.GetFullPath(local)));
            }
            catch
            {
                // What did not fit is not left to fill the run's state directory.
                await RemoveStagedAsync(owner, [.. readOnce, remote]);
                throw;
            }
        }
        return (rewrittenArguments, rewrittenEnvironment, readOnce, RewritePath(Rewrite(merged.PathPrefix)));
    }

    private async Task<bool> KillCommandAsync(ExecOwner owner, string commandId, CancellationToken ct)
        => (await RunScriptAsync(owner, KillCommandScript, [commandId], ct)).Success;

    /// <summary>The run or chat this host holds under <paramref name="ownerId"/>, or null when it holds neither.</summary>
    public async Task<ExecOwner?> HeldOwnerAsync(Guid ownerId, CancellationToken ct = default)
    {
        ExecOwner owner = ownerId;
        if (await RunExistsAsync(owner, ct)) return owner;
        owner = new ExecOwner(ownerId, Chat: true);
        return HostsChats && await RunExistsAsync(owner, ct) ? owner : null;
    }

    // The id is a run's or a chat's; a run has an environment of its own and a chat does not, so a run is the one with a pod or container.
    public async Task<int> KillAllAsync(Guid ownerId, CancellationToken ct = default)
    {
        if (await HeldOwnerAsync(ownerId, ct) is not { } owner) return 0;
        var result = await RunScriptAsync(owner, KillAllScript, [ownerId.ToString("N")], ct);
        return result.Success && int.TryParse(result.StdOut.Trim(), out var killed) ? killed : 0;
    }


    /// <summary>The directory, in the run's process directory, of the commands with no owner: one per run or chat they run in, since every chat shares a container.</summary>
    internal static string UnownedGroup(Guid? runIn) => runIn is { } holder ? $"unowned-{holder:N}" : "unowned";

    public async Task<int> KillUnownedAsync(Guid runIn, CancellationToken ct = default)
    {
        if (await HeldOwnerAsync(runIn, ct) is not { } owner) return 0;
        var result = await RunScriptAsync(owner, KillAllScript, [UnownedGroup(runIn)], ct);
        return result.Success && int.TryParse(result.StdOut.Trim(), out var killed) ? killed : 0;
    }

    // -- Terminal ----------------------------------------------------------------

    public async Task<IPtyConnection> OpenTerminalAsync(PtyOptions options, ILD.Data.Enums.NetworkMode mode, CancellationToken ct = default)
    {
        ExecOwner owner = RunPaths.OwnerOf(options.Cwd)
            ?? throw new InvalidOperationException($"a terminal for a {Noun} needs a working directory in it");

        // The route as StartCommandAsync takes it: the terminal is a process of the run, and one opened in mode Off keeps the direct route until it ends.
        var hold = await TakeRouteAsync(owner, mode, ct);
        try
        {
            var caller = CommandEnvironment.Of(options.Environment);
            caller.TryAdd("TERM", "xterm-256color");
            caller.TryAdd("ILD_API_URL", IldUrl);
            var hostOwned = HostOwnedEnvironment(owner, mode, providerId: null);
            var merged = CommandEnvironment.Merge(null, caller, hostOwned);
            var variables = ThroughIld(merged.Variables, hostOwned.Keys);
            await SyncForwardsAsync(owner, ct);

            return await OpenPtyAsync(
                owner, options.Cwd, $"terminals/{Guid.NewGuid():N}", variables, merged.PathPrefix, options.App, options.CommandLine ?? [], hold, options.Cols, options.Rows, ct);
        }
        catch
        {
            hold?.Dispose();
            throw;
        }
    }

    public async Task<AgentTerminal> OpenAgentTerminalAsync(RunCommand command, int cols, int rows, CancellationToken ct = default)
    {
        var holder = await RunHolders.ForCommandAsync(command, HostsChats, routed: false, Kind.ToString().ToLowerInvariant(), HeldOwnerAsync, ct);
        if (holder.IsOwnDisk) throw new InvalidOperationException($"a terminal for a {Noun} needs the run it belongs to");
        var owner = holder.ToExecOwner();

        // The route as StartCommandAsync takes it, held until the terminal ends.
        await using var launch = await PrepareLaunchAsync(command, owner, onProxied: null, ct);
        var (environment, readOnce) = (launch.Environment, launch.ReadOnce);
        environment.TryAdd("TERM", "xterm-256color");
        // Recorded in the owner's process directory, which KillAllAsync reads. That runs when a halted node is resumed or
        // retried, not at startup: until then, a terminal that outlived its ILD keeps running.
        var session = $"{command.OwnerId:N}/terminal-{Guid.NewGuid():N}";
        environment[AgentTerminalMark.Variable] = session;
        var pty = await OpenPtyAsync(owner, command.Start.WorkingDirectory, session, environment, launch.PathPrefix, launch.FileName, launch.Arguments, launch.Hold, cols, rows, ct);
        var terminal = new AgentTerminal(pty, async () =>
        {
            try { await pty.EndAsync(); }
            finally { await RemoveStagedAsync(owner, readOnce); }
        });
        launch.HandOver();
        return terminal;
    }

    // The terminal is the exec's stdin, so its environment never goes through it: the wrapper sources a file, which prints nothing.
    // The route hold is the pty's once it is made.
    private async Task<ExecPty> OpenPtyAsync(
        ExecOwner owner, string directory, string session, IReadOnlyDictionary<string, string> variables, string pathPrefix,
        string fileName, IReadOnlyList<string> arguments, RouteHold? hold, int cols, int rows, CancellationToken ct)
    {
        var (execEnvironment, envFile) = await DeliverEnvironmentAsync(owner, $"{owner.Id:N}/terminal-env-{Guid.NewGuid():N}", variables, ct);
        var command = new List<string> { "/bin/sh", "-c", TerminalWrapper, "sh", directory, envFile, pathPrefix, session, fileName };
        command.AddRange(arguments);

        IExecStream exec;
        try
        {
            exec = await OpenExecOrRemoveFileAsync(owner, command, execEnvironment, envFile, stdin: true, tty: true, ct);
        }
        catch
        {
            // The engine may have started it before the open was cancelled or lost.
            await TryEndTerminalAsync(owner, session, variables.ContainsKey(AgentTerminalMark.Variable) ? LogLevel.Warning : LogLevel.Debug);
            throw;
        }
        // What outlives an agent's terminal holds its token and may still write in the worktree, so its caller is told.
        Func<Task> end = variables.ContainsKey(AgentTerminalMark.Variable)
            ? () => EndTerminalAsync(owner, session)
            : () => TryEndTerminalAsync(owner, session, LogLevel.Debug);
        var pty = new ExecPty(exec, hold is null ? null : hold.Dispose, end);
        try
        {
            pty.Resize(cols, rows);
        }
        catch
        {
            pty.Dispose();
            throw;
        }
        return pty;
    }

    private async Task EndTerminalAsync(ExecOwner owner, string session)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var result = await RunScriptAsync(owner, EndTerminalScript, [session], limit.Token);
        if (!result.Success)
            throw new IOException($"the terminal's processes in the run's {Noun} could not all be ended (exit {result.ExitCode}): {result.StdErr.Trim()}");
    }

    private async Task TryEndTerminalAsync(ExecOwner owner, string session, LogLevel level)
    {
        try
        {
            await EndTerminalAsync(owner, session);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Logger?.Log(level, ex, "Could not end the terminal {Session} of {Owner}; it ends with its {Noun}", session, owner.Id, Noun);
        }
    }

    // -- Bundles -----------------------------------------------------------------

    public async Task<RunHostResult> PushBundleAsync(string targetPath, string originUrl, Stream bundle, CancellationToken ct = default)
        => ToResult(await ExecAsync(OwnerFor(targetPath), IldScript("/bin/sh", Local.LocalRunHost.CloneScript, targetPath, originUrl), bundle, null, ct));

    public async Task<RunHostResult> FetchBundleAsync(string clonePath, Stream bundle, CancellationToken ct = default)
        => ToResult(await ExecAsync(OwnerFor(clonePath), IldScript("/bin/sh", Local.LocalRunHost.FetchBundleScript, clonePath), bundle, null, ct));

    public async Task<RunHostResult> PullBundleAsync(string clonePath, string branch, bool incremental, Stream sink, CancellationToken ct = default)
    {
        string[] bundle = ["bundle", "create", "--quiet", "-", $"refs/heads/{branch}"];
        IReadOnlyList<string> args = ["git", "-C", clonePath, .. bundle, .. incremental ? new[] { "--not", "--remotes=origin" } : []];
        return ToResult(await ExecAsync(OwnerFor(clonePath), args, null, sink, ct));
    }

    private static RunHostResult ToResult(RunHostOutput output) => new(output.ExitCode, output.StdErr);

    // -- Tools -------------------------------------------------------------------

    public Task<bool> IsRunCloneAsync(string path, CancellationToken ct = default)
        => Task.FromResult(RunPaths.OwnerOf(path) is not null);

    public async Task<RunHostOutput> RunToolAsync(
        string runPath, string fileName, IReadOnlyList<string> arguments, RunToolStreams? streams = null, CancellationToken ct = default)
    {
        // Under the wrapper like a started command, so a cancelled tool (git in the run) is killed rather than left running.
        var owner = OwnerFor(runPath);
        var id = $"{owner.Id:N}/{Guid.NewGuid():N}";
        try
        {
            return await ExecAsync(owner, ["/bin/sh", "-c", CommandWrapper, "sh", "/", id, "", "", fileName, .. arguments], streams?.StandardInputFrom, streams?.StandardOutputTo, ct);
        }
        catch (Exception ex) when (ex is OperationCanceledException && ct.IsCancellationRequested || ex is ReadLimitExceededException)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try { await KillCommandAsync(owner, id, limit.Token); }
            catch (Exception killFailure) when (killFailure is not OutOfMemoryException) { Logger?.LogWarning(killFailure, "A tool in the run's {Noun} that was stopped could not be killed", Noun); }
            throw;
        }
    }

    // -- Files -------------------------------------------------------------------

    public async Task<string?> ReadTextFileAsync(string path, CancellationToken ct = default)
    {
        var limit = ReadLimits.MaxFileBytes;
        var result = await ExecAsync(
            OwnerFor(path), IldScript("/bin/bash", FileWithinLimitScript + "cat -- \"$1\"", path, limit.ToString()), null, null, ct, limit);
        if (result.ExitCode == FileTooLarge) throw new ReadLimitExceededException(limit);
        return result.Success ? result.StdOut : null;
    }

    public async Task<Stream?> OpenFileForReadAsync(string path, CancellationToken ct = default)
        => await ReadAllAsync(path, ct);

    public async Task<Stream> OpenFileForWriteAsync(string path, CancellationToken ct = default)
    {
        var content = await ReadAllAsync(path, ct) ?? throw new IOException($"{path} is not a file in the run's {Noun}");
        return new WriteBackStream(content.ToArray(), (bytes, token) => WriteFileInRunAsync(OwnerFor(path), path, new MemoryStream(bytes), readOnly: false, token));
    }

    private const int FileTooLarge = 4;

    /// <summary>Exits 3 when <c>$1</c> is not a file and <see cref="FileTooLarge"/> when it is longer than <c>$2</c> bytes, so a file past the limit is never started on.</summary>
    private const string FileWithinLimitScript = "[ -f \"$1\" ] || exit 3; [ \"$(stat -c %s -- \"$1\")\" -le \"$2\" ] || exit 4; ";

    private async Task<MemoryStream?> ReadAllAsync(string path, CancellationToken ct)
    {
        var content = new MemoryStream();
        var limit = ReadLimits.MaxFileBytes;
        var result = await ExecAsync(
            OwnerFor(path), IldScript("/bin/sh", FileWithinLimitScript + "exec cat -- \"$1\"", path, limit.ToString()), null, new CappedWriteStream(content, limit), ct);
        if (result.ExitCode == FileTooLarge) throw new ReadLimitExceededException(limit);
        if (!result.Success) return null;
        content.Position = 0;
        return content;
    }

    public async Task<long?> GetFileLengthAsync(string path, CancellationToken ct = default)
    {
        var result = await RunScriptAsync(OwnerFor(path), "[ -f \"$1\" ] || exit 3; stat -c %s -- \"$1\"", [path], ct);
        if (result.ExitCode == 3) return null;
        if (!result.Success || !long.TryParse(result.StdOut.Trim(), out var length))
            throw new IOException($"could not measure {path} in the run's {Noun}: {result.StdErr.Trim()} (exit {result.ExitCode})");
        return length;
    }

    public async Task<long?> GetFileModifiedAsync(string path, CancellationToken ct = default)
    {
        var result = await RunScriptAsync(OwnerFor(path), "[ -f \"$1\" ] || exit 3; stat -c %.9Y -- \"$1\"", [path], ct);
        if (result.ExitCode == 3) return null;
        return result.Success && AgentWritableFiles.ParseModified(result.StdOut) is { } modified
            ? modified
            : throw new IOException($"could not read when {path} in the run's {Noun} was written: {result.StdErr.Trim()} (exit {result.ExitCode})");
    }

    private async Task<Stream?> ReadRangeAsync(string path, long offset, long count, CancellationToken ct = default)
    {
        // The range is held in memory, so one longer than a file may be is refused before the command runs.
        if (count > ReadLimits.MaxFileBytes) throw new ReadLimitExceededException(ReadLimits.MaxFileBytes);
        var content = new MemoryStream();
        var result = await ExecAsync(
            OwnerFor(path), IldScript("/bin/sh", "[ -f \"$1\" ] || exit 3; tail -c \"+$(( $2 + 1 ))\" -- \"$1\" | head -c \"$3\"", path, offset.ToString(), count.ToString()),
            null, new CappedWriteStream(content, ReadLimits.MaxFileBytes), ct);
        if (!result.Success) return null;
        content.Position = 0;
        return content;
    }

    public async Task ReadFileRangeAsync(string path, long offset, long count, Func<Stream, Task> consume, CancellationToken ct = default)
    {
        await using var range = await ReadRangeAsync(path, offset, count, ct) ?? throw new FileNotFoundException($"{path} is not a file in the run's {Noun}", path);
        await consume(range);
    }

    public async Task ReplaceFileAsync(string path, Stream content, CancellationToken ct = default)
    {
        var owner = OwnerFor(path);
        var temporary = $"{path}.ild-write-{Guid.NewGuid():N}";
        var counted = new CountingStream(content);
        try
        {
            var result = await ExecAsync(owner, IldScript("/bin/sh", WriteBesideScript, path, temporary), counted, null, ct);
            if (result.Success)
            {
                // The command ends alike when its input was cut off, so what arrived is checked against what was sent.
                if (!counted.Ended) throw new IOException($"could not write {path} in the run's {Noun}: its content was not all sent");
                result = await ExecAsync(owner, IldScript("/bin/sh", MoveIntoPlaceScript, path, temporary, counted.Count.ToString(CultureInfo.InvariantCulture)), null, null, ct);
            }
            if (!result.Success) throw WriteFailed(path, result.StdErr);
        }
        catch
        {
            using var limit = new CancellationTokenSource(CleanupLimit);
            try { await RunScriptAsync(owner, "rm -f -- \"$1\"", [temporary], limit.Token); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { Logger?.LogWarning(ex, "A part-written file could not be removed from the run's {Noun}", Noun); }
            throw;
        }
    }

    public async Task WriteFileAsync(string path, Stream content, CancellationToken ct = default)
        => await WriteFileInRunAsync(OwnerFor(path), path, content, readOnly: false, ct);

    public async Task WriteFileAsync(string path, string content, CancellationToken ct = default)
    {
        await using var bytes = new MemoryStream(Encoding.UTF8.GetBytes(content));
        await WriteFileInRunAsync(OwnerFor(path), path, bytes, readOnly: false, ct);
    }

    public async Task WritePrivateFileAsync(string path, string content, CancellationToken ct = default)
    {
        await using var bytes = new MemoryStream(Encoding.UTF8.GetBytes(content));
        await WriteFileInRunAsync(OwnerFor(path), path, bytes, readOnly: false, ct, ownerOnly: true);
    }

    public async Task WriteReadOnlyFileAsync(string path, string content, CancellationToken ct = default)
    {
        await using var bytes = new MemoryStream(Encoding.UTF8.GetBytes(content));
        await WriteFileInRunAsync(OwnerFor(path), path, bytes, readOnly: true, ct);
    }

    private async Task WriteFileInRunAsync(ExecOwner owner, string path, Stream content, bool readOnly, CancellationToken ct, bool executable = false, bool ownerOnly = false)
    {
        var result = await ExecAsync(
            owner,
            IldScript("/bin/sh", WriteFileScript, path, executable ? "rx" : readOnly ? "ro" : ownerOnly ? "own" : "rw"),
            content, null, ct);
        if (!result.Success) throw WriteFailed(path, result.StdErr);
    }

    private IOException WriteFailed(string path, string error)
    {
        var message = $"could not write {path} in the run's {Noun}: {error.Trim()}";
        return RunFileDoesNotFitException.Matches(error) ? new RunFileDoesNotFitException(message) : new IOException(message);
    }

    /// <summary>A stream read on to its end, counting what it gave.</summary>
    private sealed class CountingStream(Stream inner) : Stream
    {
        public long Count { get; private set; }
        public bool Ended { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken);
            Count += read;
            Ended |= read == 0 && !buffer.IsEmpty;
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => Count; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    public async Task CreateDirectoryAsync(string path, CancellationToken ct = default)
    {
        var result = await RunScriptAsync(OwnerFor(path), "mkdir -p -- \"$1\"", [path], ct);
        if (!result.Success)
            throw new IOException($"could not create {path} in the run's {Noun}: {result.StdErr.Trim()}");
    }

    public async Task<bool> FileExistsAsync(string path, CancellationToken ct = default)
        => (await RunScriptAsync(OwnerFor(path), "[ -f \"$1\" ] && [ ! -L \"$1\" ]", [path], ct)).Success;

    /// <summary>
    /// Prints each of <c>$@</c> on a line of its own with every link followed and segments that are not there carried through as
    /// written, as <c>LocalWorktrees.ResolveLinks</c> does; a path that cannot be resolved gets an empty line. GNU
    /// <c>realpath -m</c> does it directly; an image without it (BusyBox has no <c>-m</c>) gets the deepest existing ancestor
    /// of each path resolved with <c>cd -P</c>. That fallback refuses a link to anything but a directory as the last existing
    /// component (a file or a dangling link) rather than guess where it leads.
    /// </summary>
    internal const string ResolveLinksScript = """
        out=$(realpath -m -- "$@" 2>/dev/null) && { printf '%s\n' "$out"; exit 0; }
        resolve() {
          p=$1; rest=
          while [ ! -e "$p" ] && [ ! -L "$p" ] && [ "$p" != / ]; do
            rest="/${p##*/}$rest"; p=${p%/*}; [ -n "$p" ] || p=/
          done
          if [ -d "$p" ]; then dir=$p; base=
          else [ ! -L "$p" ] || return 1; dir=${p%/*}; base=/${p##*/}; fi
          [ -n "$dir" ] || dir=/
          resolved=$(cd -P -- "$dir" 2>/dev/null && pwd -P) || return 1
          [ "$resolved" = / ] && resolved=
          res=$resolved$base$rest; printf '%s\n' "${res:-/}"
        }
        for path in "$@"; do resolve "$path" || echo; done
        """;

    public async Task<IReadOnlyList<string?>> ResolveLinksAsync(IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        var owner = OwnerFor(paths[0]);
        var result = await RunScriptAsync(owner, ResolveLinksScript, [.. paths], ct);
        var lines = result.StdOut.Split('\n')[..^1];
        if (result.Success && lines.Length == paths.Count)
            return lines.Select(line => line.StartsWith('/') ? line : null).ToList();
        // Null reads as "leads out of the worktree" to the caller, so say why it is null.
        Logger?.LogWarning("Could not resolve the links on {Paths} in the {Noun} of {Owner}: exit {ExitCode}: {Error}", string.Join(' ', paths), Noun, owner.Id, result.ExitCode, result.StdErr.Trim());
        return paths.Select(_ => (string?)null).ToList();
    }

    public async Task<bool> DirectoryExistsAsync(string path, CancellationToken ct = default)
        => (await RunScriptAsync(OwnerFor(path), "[ -d \"$1\" ]", [path], ct)).Success;

    public async Task<IReadOnlyList<(string Path, string FirstLine)>> ListFilesAsync(string directory, string namePattern, CancellationToken ct = default)
    {
        const string Script = """
            [ -d "$1" ] || exit 0
            find -P "$1" -type f -name "$2" -exec sh -c 'for f; do printf "%s\0%s\0" "$f" "$(head -n 1 -- "$f")"; done' sh {} +
            """;
        var result = await RunScriptAsync(OwnerFor(directory), Script, [directory, namePattern], ct);
        var parts = result.StdOut.Split('\0');
        var files = new List<(string, string)>();
        for (var i = 0; i + 1 < parts.Length; i += 2)
            files.Add((parts[i], parts[i + 1]));
        return files;
    }

    public async Task<bool> DeleteAsync(IEnumerable<string> paths, CancellationToken ct = default)
    {
        var all = true;
        foreach (var group in paths.GroupBy(OwnerFor))
        {
            // A run that is not running is not started again to delete files in it: they go with its pod or container, and
            // what a crashed run left must not run again. A chat's files outlive its container.
            if (!group.Key.Chat && !await IsRunningAsync(group.Key.Id, ct)) continue;
            var result = await RunScriptAsync(group.Key, "rm -rf -- \"$@\"", [.. group], ct);
            all &= result.Success;
            if (result.Success && HostsChats)
                foreach (var path in group)
                    if (RunPaths.ChatOf(path) is { } chat && path.TrimEnd('/') == RunPaths.ChatRoot(chat))
                        ChatRemoved(chat);
        }
        return all;
    }

    // -- Preview and gateway -----------------------------------------------------

    public string? RunHomeFor(string workingDirectory)
        => RunPaths.OwnerOf(workingDirectory) is { } owner ? RunPaths.HomeDirectory(owner)
            : HostsChats && RunPaths.ChatOf(workingDirectory) is { } chat ? RunPaths.ChatHome(chat)
            : null;

    public string GatewayApiUrl(string? configuredApiUrl, string? workingDirectory) => IldUrl;

    public string PreviewStateDirectoryFor(string worktreePath)
        => RunPaths.OwnerOf(worktreePath) is { } run ? $"{RunPaths.RunRoot(run)}/preview-state"
            : HostsChats && RunPaths.ChatOf(worktreePath) is { } chat ? $"{RunPaths.ChatRoot(chat)}/preview-state/{PreviewPaths.WorktreeSlug(worktreePath)}"
            : throw new InvalidOperationException($"{worktreePath} is not a worktree in a run's or chat's {Noun}");

    public async Task<string?> PreviewDataFolderAsync(Guid repositoryId, string worktreePath, CancellationToken ct = default)
    {
        if (RunPaths.OwnerOf(worktreePath) is not { } run)
            return HostsChats && RunPaths.ChatOf(worktreePath) is not null
                ? null
                : throw new InvalidOperationException($"{worktreePath} is not a worktree in a run's or chat's {Noun}");
        var folder = RunPaths.PreviewData(run);
        return (await RunScriptAsync(run, "[ -d \"$1\" ]", [folder], ct)).Success ? folder : null;
    }

    /// <summary>Whether the run's pod or container is there and running, found without starting it.</summary>
    protected abstract Task<bool> IsRunningAsync(Guid owner, CancellationToken ct);

    public Task<bool> IsRunningAsync(RunEnvironment environment, CancellationToken ct = default) => IsRunningAsync(environment.OwnerId, ct);

    /// <summary>Where the preview data repositories keep between runs is stored, on ILD's own disk. A run made with <see cref="RunEnvironmentRequest.KeepPreviewData"/> needs it.</summary>
    public PreviewDataStore? PreviewData { get; init; }

    // The exit status of the pack script when the run has no copy to put back.
    private const int NoPreviewDataCopy = 3;

    /// <summary>Fills the run's own copy from the store, unless it has one already (a retry of <see cref="CreateAsync"/>).</summary>
    private async Task FillPreviewDataAsync(Guid owner, Guid repositoryId, CancellationToken ct)
    {
        var store = PreviewData ?? throw new InvalidOperationException($"this run host has no store of preview data to fill the run's {Noun} from");
        var folder = RunPaths.PreviewData(owner);
        if ((await RunScriptAsync(owner, "[ -e \"$1\" ] || [ -L \"$1\" ]", [folder], ct)).Success) return;
        using var file = PrivateTempFile.Create("ild-preview-data-");
        await using (var sink = file.OpenWrite())
            await store.PackAsync(repositoryId, sink, ct);
        await using var archive = file.OpenRead();
        var filled = await ExecAsync(owner, IldScript("/bin/bash", "mkdir -p -- \"$1\" && exec tar -x --no-same-owner -C \"$1\"", folder), archive, null, ct);
        if (!filled.Success)
            throw new InvalidOperationException($"could not fill the run's copy of its repository's preview data in its {Noun}: {filled.StdErr.Trim()}");
    }

    /// <summary>
    /// Puts the run's copy of the preview data back in the store of <see cref="RunEnvironment.KeptPreviewDataOf"/>, before the
    /// run's objects are deleted. Only from a run that is still running: one whose pod or container stopped or went away ended some other
    /// way, and what it left is not kept. Never throws; the run is deleted whatever happened here.
    /// </summary>
    private async Task SyncPreviewDataBackAsync(RunEnvironment environment, CancellationToken ct)
    {
        if (environment.KeptPreviewDataOf is not { } repositoryId || PreviewData is not { } store) return;
        var owner = environment.OwnerId;
        try
        {
            // Asked first: running a command in a stopped run would start it again.
            if (!await IsRunningAsync(owner, ct))
            {
                Logger?.LogWarning("Run {Run} is not running, so its copy of the preview data is not kept", owner);
                return;
            }
            using var file = PrivateTempFile.Create("ild-preview-data-");
            RunHostOutput packed;
            await using (var sink = file.OpenWrite())
                packed = await ExecAsync(
                    owner, IldScript("/bin/bash", $"[ -d \"$1\" ] && [ ! -e \"$1/../{RunPaths.PreparingMarker}\" ] || exit {NoPreviewDataCopy}; exec tar -c -C \"$1\" .", RunPaths.PreviewData(owner)),
                    null, new CappedWriteStream(sink, ReadLimits.MaxPreviewDataBytes), ct);
            if (packed.ExitCode == NoPreviewDataCopy) return;
            if (!packed.Success)
            {
                Logger?.LogWarning("Could not pack the preview data of run {Run}; the stored copy is unchanged: {Error}", owner, packed.StdErr.Trim());
                return;
            }
            await using var archive = file.OpenRead();
            await store.ReplaceAsync(repositoryId, archive, ct);
        }
        catch (ReadLimitExceededException)
        {
            Logger?.LogWarning("The preview data of run {Run} is larger than the {Limit} MB ILD reads, so the stored copy is unchanged", owner, ReadLimits.MaxPreviewDataBytes / RunReadLimits.Megabyte);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger?.LogWarning(ex, "The preview data of run {Run} is not kept: it could not be put back from its {Noun}", owner, Noun);
        }
    }

    /// <summary>Where the preview proxy forwards to reach a service listening on <paramref name="port"/> in the run.</summary>
    public async Task<Uri> PreviewTargetAsync(string workingDirectory, int port, CancellationToken ct = default)
    {
        var target = OwnerFor(workingDirectory);
        if (target.Chat) throw new NotSupportedException("a service in a chat cannot be previewed");
        return new UriBuilder(Uri.UriSchemeHttp, await RunAddressAsync(target.Id, ct), port).Uri;
    }

    /// <summary>The address ILD reaches the run's pod or container at.</summary>
    protected abstract Task<string> RunAddressAsync(Guid run, CancellationToken ct);

    // -- Sweep -------------------------------------------------------------------

    /// <summary>Finds what ILD's objects there are in the engine, and decides nothing about them (<see cref="RunSweepPolicy"/> does).</summary>
    protected abstract Task<SweepFacts> FindLeftoverFactsAsync(CancellationToken ct);

    /// <summary>Deletes the network or NetworkPolicy of a direct route.</summary>
    protected abstract Task DeleteOpenRouteAsync(string name, CancellationToken ct);

    /// <summary>Whether a leftover given by its location alone, which names no run or side environment, is the engine's open route.</summary>
    protected abstract bool IsOpenRoute(string location);

    /// <summary>Whether <paramref name="ex"/> is the engine failing or being unreachable, which a sweep survives and tries again after.</summary>
    protected abstract bool IsEngineFailure(Exception ex);

    public async Task<IReadOnlyList<RunLeftover>> ListLeftoversAsync(IReadOnlySet<Guid> liveIds, CancellationToken ct = default)
    {
        try
        {
            var facts = await FindLeftoverFactsAsync(ct);
            return RunSweepPolicy.Leftovers(LeftoverKind, facts, liveIds, await RetainedRuns(ct), OpenSideEnvironments);
        }
        catch (Exception ex) when (IsEngineFailure(ex))
        {
            Logger?.LogWarning(ex, "Could not list the {Noun}s runs left behind; the next sweep tries again", Noun);
            return [];
        }
    }

    public async Task<bool> DeleteLeftoverAsync(RunLeftover leftover, CancellationToken ct = default)
    {
        if (leftover.Kind != LeftoverKind)
            throw new ArgumentException($"unknown leftover kind '{leftover.Kind}'", nameof(leftover));
        if (RunSweepPolicy.TargetOf(leftover, IsOpenRoute) is not { } target)
            return false;
        return await RemoveOrLeaveToSweepAsync($"the leftover {leftover.Location}", () => DeleteTargetAsync(target, ct));
    }

    private async Task<bool> DeleteTargetAsync(LeftoverTarget target, CancellationToken ct)
    {
        switch (target)
        {
            case LeftoverTarget.Run run:
                var request = await ReadRunRequestAsync(run.Id, ct);
                if (!await RemoveRunAsync(run.Id, ct)) return false;
                await DropCheckpointAsync(run.Id, request, ct);
                ForgetAddedAgents(run.Id);
                return true;
            case LeftoverTarget.SideEnvironment side:
                return await RemoveSideEnvironmentAsync(side.Name, ct);
            case LeftoverTarget.OpenRoute route:
                await DeleteOpenRouteAsync(route.Name, ct);
                return true;
            default:
                return false;
        }
    }

    // -- Chats -------------------------------------------------------------------

    /// <summary>Where what each chat's repositories need from the toolchain store is kept. Replaced in tests.</summary>
    internal Func<string> ChatToolsRoot { get; init; } = () => Path.Combine(ManagedAgentInstall.ResolveDataRoot(), "chat-tools");

    private readonly ConcurrentDictionary<Guid, List<RunTool>> _chatTools = new();

    // What the chat's repositories need, kept on ILD's side: a chat's agent writes everything in the chat's folder, and
    // what is asked of the toolchain store (which every run and chat shares) must not be something it can write.
    private string ChatToolsFile(Guid chat) => Path.Combine(ChatToolsRoot(), $"{chat:N}.json");

    private List<RunTool> ChatToolsOf(Guid chat)
        => _chatTools.GetOrAdd(chat, _ =>
        {
            try
            {
                var file = ChatToolsFile(chat);
                return File.Exists(file)
                    ? (System.Text.Json.JsonSerializer.Deserialize<string[]>(File.ReadAllText(file)) ?? []).Select(RunTool.Parse).OfType<RunTool>().ToList()
                    : [];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                Logger?.LogWarning(ex, "Could not read the toolchains of chat {Chat}; it gets none until a repository is cloned into it again", chat);
                return [];
            }
        });

    /// <summary>Adds what the repository at <paramref name="basePath"/> needs to the chat's toolchains, installing them now.</summary>
    public async Task AddChatToolsAsync(string chatPath, string basePath, CancellationToken ct = default)
    {
        if (!UsesToolStore || RunPaths.ChatOf(chatPath) is not { } chat) return;

        // The installer runs in another container, so nothing in the chat's own would show this work.
        using var hold = HoldChat(chatPath);

        // Every chat shares one container, so a chat gets the shared toolchains only: what only a repository's own runs hold stays out.
        var plan = RunToolDetector.Resolve(basePath);
        foreach (var skipped in plan.RepositoryTools)
            Logger?.LogInformation("Chat {Chat} does not get {Tool} from {BasePath}: only a run's repository holds a tool that is not a mise core tool", chat, skipped, basePath);
        var known = ChatToolsOf(chat);
        var added = false;
        lock (known)
        {
            foreach (var tool in plan.Toolchains)
            {
                if (known.FirstOrDefault(t => t.Name == tool.Name) is { } existing)
                {
                    if (existing != tool)
                        Logger?.LogWarning("Chat {Chat} already has {Existing}, so {Tool} from {BasePath} is not added", chat, existing, tool, basePath);
                    continue;
                }
                known.Add(tool);
                added = true;
            }
            if (added)
            {
                Directory.CreateDirectory(ChatToolsRoot());
                File.WriteAllText(ChatToolsFile(chat), System.Text.Json.JsonSerializer.Serialize(known.Select(t => t.ToString())));
            }
        }

        // Installed now, in the clone call, rather than on the chat's next command.
        if (added) await ChatEnvironmentAsync(chat, ct);
    }

    /// <summary>The variables (<c>NAME=value</c>) every command of the chat starts with besides its caller's: its toolchains on <c>PATH</c>.</summary>
    private async Task<IReadOnlyList<string>> ChatEnvironmentAsync(Guid chat, CancellationToken ct)
    {
        if (!UsesToolStore) return [];

        List<RunTool> tools;
        var known = ChatToolsOf(chat);
        lock (known) tools = [.. known];
        var tooling = await ToolsForAsync($"Chat {chat}", new RunToolPlan(tools, tools.Select(t => t.ToString()).ToList()), null, ct);
        var environment = tooling?.For(RunPaths.ChatHome(chat)) ?? [];
        // The chat container's own environment names none of this (each command is given its PATH), so what has been handed to a chat is remembered here.
        foreach (var path in RunToolStore.ActivePaths(environment))
            _chatPaths[path] = Time.GetUtcNow();
        return environment;
    }

    private readonly ConcurrentDictionary<string, DateTimeOffset> _chatPaths = new(StringComparer.Ordinal);

    // The store paths this ILD has given a chat's commands, for as long as one could still be running: a command lives no longer than the chat
    // container, which goes after its idle timeout, but a running command keeps it busy, so a week stands for "still running". With no idle timeout it is for good.
    private IReadOnlyList<string> ChatPathsInUse()
    {
        var oldest = ChatIdleTimeout == TimeSpan.Zero ? DateTimeOffset.MinValue : Time.GetUtcNow() - TimeSpan.FromDays(7);
        return [.. _chatPaths.Where(p => p.Value >= oldest).Select(p => p.Key)];
    }

    /// <summary>The chat's folder was deleted: forget what was kept about it.</summary>
    private void ChatRemoved(Guid chat)
    {
        _chatTools.TryRemove(chat, out _);
        try { File.Delete(ChatToolsFile(chat)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }


    public string ChatFolderPath(Guid chatId, string localRoot)
        => HostsChats ? RunPaths.ChatRoot(chatId) : throw new NotSupportedException($"this host does not keep chats in a {Noun}");

    public async Task<string> CreateChatFolderAsync(Guid chatId, string localRoot, CancellationToken ct = default)
    {
        if (!HostsChats) throw new NotSupportedException($"this host does not keep chats in a {Noun}");
        var home = await ExecAsync(new ExecOwner(chatId, Chat: true), ["/bin/bash", "-c", HomeScript, "bash", RunPaths.ChatHome(chatId)], null, null, ct);
        if (!home.Success)
            throw new IOException($"could not make the chat's folder in the {Noun}: {home.StdErr.Trim()}");
        return RunPaths.ChatRoot(chatId);
    }

    public async Task<IReadOnlyList<string>> ListDirectoriesAsync(string directory, CancellationToken ct = default)
    {
        const string Script = """for d in "$1"/*/; do d="${d%/}"; [ -d "$d" ] && [ ! -L "$d" ] && printf '%s\0' "${d##*/}"; done; exit 0""";
        var result = await RunScriptAsync(OwnerFor(directory), Script, [directory], ct);
        return result.StdOut.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    public async Task<bool> EntryExistsAsync(string path, CancellationToken ct = default)
        => (await RunScriptAsync(OwnerFor(path), "[ -e \"$1\" ] || [ -L \"$1\" ]", [path], ct)).Success;

    // -- Chat idleness -----------------------------------------------------------

    /// <summary>The clock the chat's idleness is measured on.</summary>
    internal TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>How long the chat container may be idle before <see cref="ReapIdleChatAsync"/> removes it; zero never does.</summary>
    protected virtual TimeSpan ChatIdleTimeout => TimeSpan.Zero;

    /// <summary>What the host does for the pod or container every chat shares.</summary>
    protected abstract IChatEngine ChatEngine { get; }

    private ChatKeeper? _chat;

    private ChatKeeper Chat => LazyInitializer.EnsureInitialized(ref _chat, () => new ChatKeeper(ChatEngine, ChatIdleTimeout, Time, Noun, Logger))!;

    /// <summary>
    /// Removes the chat container or pod when it has been idle for the timeout; its volume or claim and network stay. Never
    /// touches a run's container or pod: it goes by the chat container's name, not by what ILD manages.
    /// </summary>
    public async Task ReapIdleChatAsync(CancellationToken ct = default)
    {
        if (HostsChats) await Chat.ReapIdleAsync(ct);
    }

    /// <summary>Counts the chat that holds <paramref name="chatPath"/> as busy until the result is disposed.</summary>
    public IDisposable HoldChat(string chatPath) => HostsChats ? Chat.Begin() : ChatWork.None;

    // -- Exec --------------------------------------------------------------------

    private ExecOwner OwnerFor(string path)
        => RunHolders.FromPath(path, HostsChats) is { IsOwnDisk: false } holder ? holder.ToExecOwner()
            : throw new RunUnreachableException($"{path} is not a path in a run's or chat's {Noun}");

    private async Task<IExecStream> OpenExecAsync(
        ExecOwner owner, IReadOnlyList<string> command, IReadOnlyDictionary<string, string>? environment, bool stdin, bool tty, CancellationToken ct)
    {
        // Counted before the stream is opened, since opening it is what makes the chat container when it is missing.
        ChatWork? work = owner.Chat ? Chat.Begin() : null;
        try
        {
            var stream = await OpenExecStreamAsync(owner, command, environment, stdin, tty, asRoot: false, ct);
            return work is null ? stream : new ChatExecStream(stream, work);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not RunPodLostException)
        {
            work?.Dispose();
            throw new RunUnreachableException($"could not run a command in the {Noun} of {(owner.Chat ? "chat" : "run")} {owner.Id:N}: {ex.Message}", ex);
        }
        catch
        {
            work?.Dispose();
            throw;
        }
    }

    // -- Provider sign-in --------------------------------------------------------

    /// <summary>The home of the CLI in a sign-in container or pod, where it writes its login.</summary>
    protected const string SignInHome = "/tmp/home";

    // Reads one regular, non-empty file of at most the import's cap in the home, as base64; nothing else is printed.
    private const string ReadLoginScript = """
        f="$3/$1"
        { [ -f "$f" ] && [ ! -L "$f" ]; } || exit 3
        size=$(stat -c %s -- "$f") || exit 3
        { [ "$size" -gt 0 ] && [ "$size" -le "$2" ]; } || exit 3
        base64 -w0 -- "$f"
        """;

    public string SignInHomeDirectory => SignInHome;

    public string SignInIldUrl => IldUrl;

    // Prints "F name base64" for a file, "U name" for one not to be read and "E name" for a folder's entry.
    internal const string SnapshotScript = """
        cd -- "$1" || exit 1
        real=$(pwd -P) || exit 1
        max=$2; shift 2
        while [ $# -gt 0 ] && [ "$1" != -- ]; do
            f=$1; shift
            { [ -e "$f" ] || [ -L "$f" ]; } || continue
            if [ -f "$f" ] && [ "$(readlink -f -- "$f")" = "$real/$f" ] && [ "$(stat -c %s -- "$f")" -le "$max" ] \
                && text=$(base64 -w0 < "$f"); then
                printf 'F %s %s\n' "$f" "$text"
            else
                printf 'U %s\n' "$f"
            fi
        done
        [ $# -eq 0 ] || shift
        for d; do
            for e in "$d"/* "$d"/.[!.]*; do
                [ ! -e "$e" ] || printf 'E %s\n' "$e"
            done
        done
        """;

    private const string CommandsScript = """IFS=:; for d in $PATH; do for f in "$d"/*; do [ ! -x "$f" ] || printf '%s\n' "$f"; done; done""";

    // Writes stdin to "$1", making its folder. A read-only file is restricted once written: a umask doing it would also
    // make the folder one that nothing can be written into.
    internal static string WriteSignInFileScript(bool readOnly)
        => """umask 077; mkdir -p -- "$(dirname -- "$1")" && cat > "$1" """ + (readOnly ? """&& chmod 0400 -- "$1" """ : "");

    private const string SignInEnvironmentFile = ".ild/env";

    private async Task<HomeSnapshot> SnapshotSignInAsync(Guid id, IReadOnlyList<string> files, IReadOnlyList<string> folders, CancellationToken ct)
    {
        var result = await RunScriptAsync(id, SnapshotScript,
            [SignInHome, SettingsReadLimit.MaxBytes.ToString(System.Globalization.CultureInfo.InvariantCulture), .. files, "--", .. folders], ct);
        if (!result.Success)
            throw new InvalidOperationException($"could not read the CLI's settings in the sign-in {Noun}: {result.StdErr.Trim()}");

        var content = new Dictionary<string, string>(StringComparer.Ordinal);
        var unreadable = new List<string>();
        var entries = new List<string>();
        foreach (var line in result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var rest = line[2..];
            if (line[0] == 'E') entries.Add(rest);
            else if (line[0] == 'U') unreadable.Add(rest);
            else
            {
                var split = rest.IndexOf(' ');
                content[rest[..split]] = Encoding.UTF8.GetString(Convert.FromBase64String(rest[(split + 1)..]));
            }
        }
        return new HomeSnapshot(content, unreadable, entries);
    }

    private async Task WriteSignInFileAsync(Guid id, string relativePath, string text, CancellationToken ct, bool readOnly = false)
    {
        using var content = new MemoryStream(Encoding.UTF8.GetBytes(text));
        var written = await ExecAsync(id, IldScript("/bin/sh", WriteSignInFileScript(readOnly), $"{SignInHome}/{relativePath}"), content, null, ct);
        if (!written.Success)
            throw new IOException($"could not write {relativePath} in the sign-in {Noun}: {written.StdErr.Trim()}");
    }

    // The files the CLI starts from and, in a file its wrapper removes, its environment: nothing of it goes in a command line.
    private async Task PrepareSignInAsync(Guid id, SignInSetup setup, CancellationToken ct)
    {
        foreach (var (path, text) in setup.Files)
            await WriteSignInFileAsync(id, path, text, ct, setup.ReadOnlyFiles.Contains(path));

        var variables = new Dictionary<string, string>(StringComparer.Ordinal) { ["ILD_API_URL"] = IldUrl };
        var proxied = new List<string>();
        if (setup.Mode != ILD.Data.Enums.NetworkMode.Off
            && new ILD.Core.Services.Implementations.Network.EgressProxyOptions(EgressProxyPort > 0, EgressProxyPort)
                .ClientUrl(Credentials, new ILD.Core.Services.Implementations.Network.LaunchScope(ILD.Core.Services.Implementations.Network.LaunchKind.SignIn, Provider: setup.ProviderId)) is { } proxy)
            foreach (var (name, value) in AgentIsolation.EgressProxyEnvironment(proxy))
            {
                variables[name] = value;
                proxied.Add(name);
            }
        foreach (var (name, value) in setup.Environment)
            if (value is not null) variables[name] = value;

        var unset = string.Concat(setup.Environment.Where(e => e.Value is null).Select(e => $"unset {e.Key}\n"));
        await WriteSignInFileAsync(id, SignInEnvironmentFile, unset + CommandEnvironment.ShellExports(ThroughIld(variables, proxied)), ct);
    }

    private async Task<IReadOnlySet<string>> SignInCommandsAsync(Guid id, CancellationToken ct)
    {
        var result = await ExecAsync(id, ["/bin/sh", "-c", CommandsScript], null, null, ct);
        return result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// A terminal for a provider's login in a short-lived pod or container of the runner image of its own: the agent from the
    /// toolchain store (installed first if it is missing), a way out to the provider for the OAuth flow, and none of what a chat or
    /// run has. It writes the credentials that the model gateway keeps from agents, so nothing else shares it. It goes when the
    /// result is disposed, or on a failure to start.
    /// </summary>
    public async Task<SignInTerminal> OpenSignInAsync(ManagedAgent? agent, string command, IReadOnlyList<string> arguments, int cols, int rows, CancellationToken ct, SignInSetup? setup = null)
    {
        var id = Guid.NewGuid();
        var name = RunNames.SignIn(id);
        _signIns[name] = 0;
        _execNames[id] = name;

        async Task RemoveAsync()
        {
            _execNames.TryRemove(id, out _);
            // Forgotten whether or not the removal works, so the sweep can remove what it did not.
            _signIns.TryRemove(name, out _);
            await RemoveOrLeaveToSweepAsync(name, () => RemoveSideEnvironmentAsync(name, CancellationToken.None));
        }

        try
        {
            // Only the agent being signed in; none when there is none to install.
            var agents = agent is null ? (IReadOnlyList<RunAgent>)[] : Agents().Where(a => a.Agent.Key == agent.Key).ToList();
            var tools = await ToolsForAsync("The provider sign-in", new RunToolPlan([], []), agents, null, ct);
            await StartSignInAsync(name, id, tools, setup, ct);
            IReadOnlySet<string>? commands = null;
            if (setup is not null)
            {
                await PrepareSignInAsync(id, setup, ct);
                commands = await SignInCommandsAsync(id, ct);
            }

            var exec = await OpenExecAsync(id, SignInTerminalCommand(command, arguments), environment: null, stdin: true, tty: true, ct);
            var pty = new ExecPty(exec);
            pty.Resize(cols, rows);

            return new SignInTerminal(pty, (path, token) => ReadSignInFileAsync(id, path, token), RemoveAsync,
                (files, folders, token) => SnapshotSignInAsync(id, files, folders, token), commands);
        }
        catch
        {
            await RemoveAsync();
            throw;
        }
    }

    /// <summary>
    /// Make the sign-in's pod or container under <paramref name="name"/>, with <see cref="SignInHome"/> as its home and
    /// <paramref name="tools"/> mounted read-only, and wait until it runs. No volume of a run or chat, and no run label.
    /// </summary>
    protected abstract Task StartSignInAsync(string name, Guid id, RunToolEnvironment? tools, SignInSetup? setup, CancellationToken ct);

    // The text of a login file in a sign-in environment's home, by its path relative to it; null when it is not a regular file of a size worth reading.
    private async Task<string?> ReadSignInFileAsync(Guid id, string relativePath, CancellationToken ct)
    {
        var result = await RunScriptAsync(id, ReadLoginScript, [relativePath, CredentialImport.MaxBytes.ToString(System.Globalization.CultureInfo.InvariantCulture), SignInHome], ct);
        if (result.ExitCode == 3) return null;
        if (!result.Success)
            throw new InvalidOperationException($"could not read {relativePath} in the sign-in {Noun}: {result.StdErr.Trim()}");
        return Encoding.UTF8.GetString(Convert.FromBase64String(result.StdOut.Trim()));
    }

    // The command that starts a sign-in CLI in its home, in a terminal.
    private static IReadOnlyList<string> SignInTerminalCommand(string command, IReadOnlyList<string> arguments)
        => ["/bin/sh", "-c", "mkdir -p -- \"$HOME\" && cd -- \"$HOME\" && { [ ! -f .ild/env ] || { . ./.ild/env; rm -f .ild/env; }; } && exec env TERM=xterm-256color \"$@\"", "sh",
            Path.IsPathRooted(command) ? Path.GetFileName(command) : command, .. arguments];

    // Reads a script from stdin into a file, then runs it with the arguments, so what the script runs does not read
    // the rest of the script as its own input.
    private static readonly string[] ScriptFromStdin =
        ["/bin/bash", "-c", "f=$(mktemp) && cat > \"$f\" && exec bash \"$f\" \"$@\"", "bash"];

    /// <summary>The PATH ILD's own scripts run with in a run: the system's directories only, none the agent writes to.</summary>
    internal const string FixedPath = "/usr/sbin:/usr/bin:/sbin:/bin";

    /// <summary>
    /// A script of ILD's own as a command: run with an empty environment and <see cref="FixedPath"/>, so nothing the agent put in the
    /// run's PATH, BASH_ENV or ENV is run by it. The environment is cleared by the command because an exec's Env can only add.
    /// </summary>
    internal static string[] IldScript(string shell, string script, params string[] arguments)
        => ["/usr/bin/env", "-i", "PATH=" + FixedPath, shell, "-c", script, Path.GetFileName(shell), .. arguments];

    protected Task<RunHostOutput> RunScriptAsync(ExecOwner owner, string script, IReadOnlyList<string> arguments, CancellationToken ct)
        => ExecAsync(owner, IldScript("/bin/bash", script, arguments.ToArray()), null, null, ct);

    /// <summary>
    /// A command in the run, to its end. <paramref name="stdin"/> is sent and closed; <paramref name="stdout"/> receives
    /// the output when given, otherwise it is collected as text.
    /// </summary>
    private async Task<RunHostOutput> ExecAsync(
        ExecOwner owner, IReadOnlyList<string> command, Stream? stdin, Stream? stdout, CancellationToken ct, long? collectedLimit = null)
    {
        using var exec = await OpenExecAsync(owner, command, environment: null, stdin is not null, tty: false, ct);
        using var collected = new MemoryStream();
        using var errors = new MemoryStream();
        using var errorsKept = new TruncatingWriteStream(errors, StderrKeptBytes);
        // Output ILD keeps stops at the limit: the command is stopped there, not read to its end and cut afterwards.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var output = Drain(exec.Stdout, stdout ?? new CappedWriteStream(collected, collectedLimit ?? ReadLimits.MaxOutputBytes), stop);
        var failures = Drain(exec.Stderr!, errorsKept, stop);

        int? status;
        try
        {
            if (stdin is not null)
            {
                try
                {
                    var buffer = new byte[64 * 1024];
                    int read;
                    while ((read = await stdin.ReadAsync(buffer, stop.Token)) > 0)
                        await exec.WriteStdinAsync(buffer.AsMemory(0, read), stop.Token);
                    await exec.CloseStdinAsync(stop.Token);
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or System.Net.WebSockets.WebSocketException)
                {
                    // The command ended without reading it all; its status says how.
                }
            }

            status = await exec.Status.WaitAsync(stop.Token);
            await Task.WhenAll(output, failures);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && stop.IsCancellationRequested)
        {
            await output;
            throw;
        }
        var stderr = Encoding.UTF8.GetString(errors.ToArray());
        if (errorsKept.Truncated)
            stderr += "\n…truncated\n";
        if (status is null)
            stderr += $"the connection to the run's {Noun} ended before the command did\n";
        return new RunHostOutput(status ?? ExecRunProcess.ConnectionLostExitCode, Encoding.UTF8.GetString(collected.ToArray()), stderr);
    }

    /// <summary>What of a command's stderr is kept: it is read by a person, so past this it is cut with a marker.</summary>
    private const int StderrKeptBytes = 64 * 1024;

    private static async Task Drain(Stream from, Stream to, CancellationTokenSource stop)
    {
        try { await from.CopyToAsync(to, stop.Token); }
        catch (ReadLimitExceededException)
        {
            stop.Cancel();
            throw;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or System.Net.WebSockets.WebSocketException) { }
    }

    private sealed class WriteBackStream : MemoryStream
    {
        private readonly Func<byte[], CancellationToken, Task> _store;
        private readonly byte[] _original;
        private bool _stored;

        public WriteBackStream(byte[] content, Func<byte[], CancellationToken, Task> store)
        {
            _store = store;
            _original = content;
            Write(content);
            Position = 0;
        }

        /// <summary>Only an edit is stored back: a stream nobody wrote to, or saved with the same bytes, leaves the file alone.</summary>
        private bool Changed(out byte[] edited)
        {
            edited = ToArray();
            return !edited.AsSpan().SequenceEqual(_original);
        }

        public override async ValueTask DisposeAsync()
        {
            if (!_stored)
            {
                _stored = true;
                if (Changed(out var edited)) await _store(edited, CancellationToken.None);
            }
            await base.DisposeAsync();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_stored)
            {
                _stored = true;
                if (Changed(out var edited)) _store(edited, CancellationToken.None).GetAwaiter().GetResult();
            }
            base.Dispose(disposing);
        }
    }
}

/// <summary>A declared forward as a run's or chat's environment answers it: <c>127.0.0.1:LocalPort</c> reaches <c>Host:Port</c> through the egress proxy.</summary>
public sealed record RunForward(int LocalPort, string Host, int Port);
