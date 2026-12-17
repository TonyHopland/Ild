using System.Net;
using System.Net.Sockets;
using ILD.Data.Enums;

namespace ILD.Core.Services.Implementations.Network;

/// <summary>
/// Looks at the first bytes a client sends through an approved <c>CONNECT</c> tunnel (<c>docs/adr/0019</c>). A TLS ClientHello
/// must name the host the tunnel was approved for: the server name is the only thing in the clear that says where the
/// connection really goes, and behind a shared CDN a different name reaches a different site (domain fronting). Nothing is
/// decrypted; bytes the client sent are held until the name is known, bytes from the upstream are never held.
/// </summary>
internal sealed class ConnectTunnelInspector
{
    private readonly EgressPolicySnapshot _snapshot;
    private readonly INetworkLogRecorder _log;
    private readonly string _host;
    private readonly int _port;
    private readonly Guid? _aiProviderId;
    private readonly string? _installer;
    private readonly NetworkDecision _decision;
    private readonly byte[] _leftover;
    private readonly bool _hostIsAddress;

    /// <param name="decision">What the mode and lists said of the <c>CONNECT</c> host; advisory means nothing is blocked.</param>
    /// <param name="leftover">Bytes that arrived in the same read as the <c>CONNECT</c> request.</param>
    public ConnectTunnelInspector(EgressPolicySnapshot snapshot, INetworkLogRecorder log, EgressProxy.ProxyRequest request, NetworkDecision decision, ReadOnlySpan<byte> leftover)
    {
        _snapshot = snapshot;
        _log = log;
        _host = request.Host;
        _port = request.Port;
        _aiProviderId = request.AiProviderId;
        _installer = request.Installer;
        _decision = decision;
        _leftover = leftover.ToArray();
        _hostIsAddress = IPAddress.TryParse(_host.Trim('[', ']'), out _);
    }

    /// <summary>The client-to-upstream copy of the tunnel: classify the first bytes, then pass everything on.</summary>
    public async Task CopyRequestAsync(NetworkStream client, NetworkStream upstream, CancellationToken ct, Action touch)
    {
        var buffer = new byte[Math.Max(_leftover.Length, 4096)];
        _leftover.CopyTo(buffer, 0);
        var filled = _leftover.Length;
        while (true)
        {
            if (filled > 0 && !TlsClientHello.StartsHandshake(buffer.AsSpan(0, filled)))
                break;

            if (TlsClientHello.RecordLength(buffer.AsSpan(0, filled)) is { } length)
            {
                if (length > EgressProxy.MaxHeadBytes)
                    await RefuseAsync(client, "TLS ClientHello is larger than the proxy reads", ct).ConfigureAwait(false);
                if (filled >= length)
                {
                    if (await ClassifyAsync(client, TlsClientHello.ReadServerName(buffer.AsSpan(0, length)), ct).ConfigureAwait(false))
                        break;
                }
                else if (buffer.Length < length)
                {
                    Array.Resize(ref buffer, length);
                }
            }

            var read = await client.ReadAsync(buffer.AsMemory(filled), ct).ConfigureAwait(false);
            // The client ended before the record did: what it held was never classified, so none of it goes on.
            if (read == 0) return;
            touch();
            filled += read;
        }

        if (filled > 0)
            await upstream.WriteAsync(buffer.AsMemory(0, filled), ct).ConfigureAwait(false);
        await EgressRelay.CopyAsync(client, upstream, ct, touch).ConfigureAwait(false);
    }

    /// <summary>Whether the held bytes may go on; a refusal throws, which resets the tunnel.</summary>
    private async Task<bool> ClassifyAsync(NetworkStream client, string? serverName, CancellationToken ct)
    {
        if (serverName is null)
        {
            if (!_hostIsAddress)
                await RefuseOrNoteAsync(client, "TLS ClientHello names no server (an encrypted server name is not accepted)", ct).ConfigureAwait(false);
            return true;
        }

        var name = EgressRules.NormalizeHost(serverName);
        if (_hostIsAddress)
        {
            // A client sends no name for an address, so a name here is a host the address was not approved for: judged as if it had been asked for.
            if (EgressRules.LooksLikePattern(name))
            {
                _log.Record(name, _port, NetworkDecision.Blocked, _aiProviderId, "malformed host name", _installer);
                await ResetAsync(client, ct).ConfigureAwait(false);
            }
            var decision = _snapshot.Decide(name, _aiProviderId, _installer);
            if (!_log.Record(name, _port, decision, _aiProviderId, installer: _installer) || decision == NetworkDecision.Blocked)
                await ResetAsync(client, ct).ConfigureAwait(false);
            return true;
        }

        if (name != _host)
            await RefuseOrNoteAsync(client, $"TLS name {name} differs from the host asked for", ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>A mismatch ends the tunnel, except in monitor mode, where nothing is blocked and the row is advisory.</summary>
    private async Task RefuseOrNoteAsync(NetworkStream client, string reason, CancellationToken ct)
    {
        if (_decision == NetworkDecision.Advisory)
            _log.Record(_host, _port, NetworkDecision.Advisory, _aiProviderId, reason, _installer);
        else
            await RefuseAsync(client, reason, ct).ConfigureAwait(false);
    }

    private async Task RefuseAsync(NetworkStream client, string reason, CancellationToken ct)
    {
        _log.Record(_host, _port, NetworkDecision.Blocked, _aiProviderId, reason, _installer);
        await ResetAsync(client, ct).ConfigureAwait(false);
    }

    private static async Task ResetAsync(NetworkStream client, CancellationToken ct)
    {
        await client.WriteAsync(EgressProxy.TlsAccessDeniedAlert, ct).ConfigureAwait(false);
        throw new InvalidOperationException("The TLS name inside the tunnel was refused.");
    }
}
