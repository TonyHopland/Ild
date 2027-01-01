using System.Collections.Concurrent;
using System.Net.Sockets;
using ILD.Data.Enums;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations.Network;

/// <summary>
/// The half of an egress path that is the same however the destination was
/// learned: a client socket joined to an upstream socket byte for byte, with the
/// pairing kept where the policy can reach it.
///
/// <para>
/// <see cref="EgressProxy"/> learns its destination from a <c>CONNECT</c> target,
/// a <c>Host</c> header or a TLS SNI; <see cref="EgressForwarder"/> reads it off a
/// declared forward. Both relay through here, so blacklisting a host mid-transfer
/// resets an open relay of either kind, by one piece of code.
/// </para>
/// </summary>
public sealed class EgressRelay
{
    private readonly IEgressPolicy _policy;
    private readonly INetworkLogRecorder _log;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<long, Tunnel> _tunnels = new();
    private long _nextTunnelId;
    private readonly TimeSpan _idleTimeout;
    private readonly TimeProvider _time;

    /// <param name="time">The clock the idle timeout runs on; the system clock unless a test drives it.</param>
    public EgressRelay(IEgressPolicy policy, INetworkLogRecorder log, ILogger logger, TimeSpan idleTimeout, TimeProvider? time = null)
    {
        _idleTimeout = idleTimeout;
        _time = time ?? TimeProvider.System;
        _policy = policy;
        _log = log;
        _logger = logger;
    }

    public int OpenCount => _tunnels.Count;

    /// <summary>
    /// Join <paramref name="client"/> to <paramref name="upstream"/> until either
    /// direction ends.
    ///
    /// <para>
    /// The pair is registered against <paramref name="host"/> before
    /// <paramref name="onOpen"/> tells either side anything, so a host blacklisted
    /// from here on is re-judged rather than keeping a live relay nothing can see.
    /// It is judged once more as soon as it is registered, for a block saved while the
    /// caller was resolving and dialling; <paramref name="underPolicy"/> is false for a
    /// destination no network policy applies to.
    /// <paramref name="onOpen"/> runs on the relay's own token so that a reset in
    /// that window closes the connection rather than completing a handshake the
    /// policy has already withdrawn.
    /// </para>
    ///
    /// <para>
    /// <paramref name="handle"/> lets the caller have the open relay judged under another host as well, and reset it.
    /// </para>
    ///
    /// <para>
    /// <paramref name="copyRequest"/> and <paramref name="copyResponse"/> replace
    /// the byte-for-byte copy of one direction (from, to, token) for a caller that
    /// must look at what it relays; null copies untouched.
    /// </para>
    /// </summary>
    public async Task RelayAsync(
        NetworkStream client,
        NetworkStream upstream,
        string host,
        int port,
        Guid? aiProviderId,
        CancellationToken stoppingToken,
        Func<CancellationToken, Task>? onOpen = null,
        Func<NetworkStream, NetworkStream, CancellationToken, Action, Task>? copyRequest = null,
        Func<NetworkStream, NetworkStream, CancellationToken, Action, Task>? copyResponse = null,
        string? installer = null,
        LogOwner owner = default,
        TunnelHandle? handle = null,
        bool underPolicy = true)
    {
        var id = Interlocked.Increment(ref _nextTunnelId);
        using var tunnel = new Tunnel(host, port, aiProviderId, installer, owner, _idleTimeout, _time, stoppingToken);
        _tunnels[id] = tunnel;
        handle?.Bind(name => { tunnel.Named = name; _ = ResetIfBlockedAsync(tunnel); }, tunnel.Reset);
        try
        {
            if (underPolicy)
            {
                ResetIfBlocked(await _policy.GetAsync(tunnel.Token).ConfigureAwait(false), tunnel);
                if (tunnel.Token.IsCancellationRequested)
                    return;
            }

            if (onOpen is not null)
                await onOpen(tunnel.Token).ConfigureAwait(false);

            // Each direction ends on its own: a client that half-closes after
            // sending its request must still receive the response, so its EOF is
            // passed on as a send-shutdown rather than ending the whole tunnel.
            // A failure (reset, cancellation) on either side ends both.
            await Task.WhenAll(
                PumpAsync(client, upstream, tunnel, copyRequest),
                PumpAsync(upstream, client, tunnel, copyResponse)).ConfigureAwait(false);
        }
        finally
        {
            _tunnels.TryRemove(id, out _);
            tunnel.Reset();
        }
    }

    /// <summary>
    /// Re-judge every open relay against the lists as they now stand and reset the
    /// ones that have become blocked, recording each as blocked.
    /// </summary>
    public async Task ResetNewlyBlockedAsync()
    {
        try
        {
            var snapshot = await _policy.GetAsync().ConfigureAwait(false);
            foreach (var tunnel in _tunnels.Values)
                ResetIfBlocked(snapshot, tunnel);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not re-judge open tunnels after a policy change");
        }
    }

    /// <summary>Re-judges one relay, as it was named to the policy by the caller that opened it and by a name found inside it.</summary>
    private async Task ResetIfBlockedAsync(Tunnel tunnel)
    {
        try
        {
            ResetIfBlocked(await _policy.GetAsync().ConfigureAwait(false), tunnel);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not re-judge a tunnel after it was named");
        }
    }

    /// <summary>Resets the relay when either host it is judged under is blocked, recording the row under that host.</summary>
    private void ResetIfBlocked(EgressPolicySnapshot snapshot, Tunnel tunnel)
    {
        foreach (var host in tunnel.Hosts)
        {
            if (snapshot.Decide(host, tunnel.AiProviderId, tunnel.Installer) != NetworkDecision.Blocked)
                continue;
            _log.Record(host, tunnel.Port, NetworkDecision.Blocked, tunnel.AiProviderId, installer: tunnel.Installer, owner: tunnel.Owner);
            tunnel.Reset();
            return;
        }
    }

    /// <summary>Ends every open relay, whatever the policy says — the shutdown path.</summary>
    public void ResetAll()
    {
        foreach (var tunnel in _tunnels.Values)
            tunnel.Reset();
    }

    private static async Task PumpAsync(NetworkStream from, NetworkStream to, Tunnel tunnel,
        Func<NetworkStream, NetworkStream, CancellationToken, Action, Task>? copy)
    {
        try
        {
            if (copy is null)
                await CopyAsync(from, to, tunnel.Token, tunnel.Touch).ConfigureAwait(false);
            else
                await copy(from, to, tunnel.Token, tunnel.Touch).ConfigureAwait(false);
            to.Socket.Shutdown(SocketShutdown.Send);
        }
        catch (Exception)
        {
            tunnel.Reset();
        }
    }

    /// <summary>Copies until EOF, calling <paramref name="touch"/> for every read that returns bytes, so the idle timer sees it.</summary>
    internal static async Task CopyAsync(NetworkStream from, NetworkStream to, CancellationToken ct, Action touch)
    {
        var buffer = new byte[81920];
        int read;
        while ((read = await from.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            touch();
            await to.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
    }

    private sealed class Tunnel : IDisposable
    {
        private readonly CancellationTokenSource _idleTimer;
        private readonly CancellationTokenSource _cts;
        private readonly TimeSpan _idle;

        public Tunnel(string host, int port, Guid? aiProviderId, string? installer, LogOwner owner, TimeSpan idleTimeout, TimeProvider time, CancellationToken stopping)
        {
            _idle = idleTimeout;
            _idleTimer = new CancellationTokenSource(idleTimeout, time);
            Host = host;
            Port = port;
            AiProviderId = aiProviderId;
            Installer = installer;
            Owner = owner;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(stopping, _idleTimer.Token);
        }

        private volatile string? _named;

        public string Host { get; }

        /// <summary>A host name the relay turned out to be going to, judged as well as <see cref="Host"/>.</summary>
        public string? Named { get => _named; set => _named = value; }

        public IEnumerable<string> Hosts => Named is { } named ? [Host, named] : [Host];
        public int Port { get; }
        public Guid? AiProviderId { get; }
        public string? Installer { get; }
        public LogOwner Owner { get; }
        public CancellationToken Token => _cts.Token;

        /// <summary>Bytes moved: the idle timer starts over.</summary>
        public void Touch()
        {
            try { _idleTimer.CancelAfter(_idle); } catch (ObjectDisposedException) { }
        }

        public void Reset()
        {
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            _cts.Dispose();
            _idleTimer.Dispose();
        }
    }
}

/// <summary>
/// What a caller that looks inside a relay may do to it: name the host it is really going to, so the policy judges
/// the relay under that name too, and end it. Bound to the relay once it is open; before that, and after it ends, it does nothing.
/// </summary>
public sealed class TunnelHandle
{
    private volatile Action<string>? _name;
    private volatile Action? _reset;

    internal void Bind(Action<string> name, Action reset)
    {
        _name = name;
        _reset = reset;
    }

    /// <summary>From now on the policy judges this relay under <paramref name="host"/> as well as the host it was opened for, and either being blocked resets it.</summary>
    public void AlsoJudgeAs(string host) => _name?.Invoke(host);

    public void Reset() => _reset?.Invoke();
}
