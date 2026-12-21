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
    /// <summary>Why a tunnel ends. <paramref name="Logged"/>: the Blocked row under <paramref name="Host"/> is already recorded.</summary>
    private readonly record struct Refusal(string Host, string? Reason, bool Logged = false);

    private readonly EgressPolicySnapshot _snapshot;
    private readonly INetworkLogRecorder _log;
    private readonly EgressProxy.ProxyRequest _request;
    private readonly NetworkDecision _decision;
    private readonly byte[] _leftover;
    private readonly bool _hostIsAddress;

    /// <param name="decision">What the mode and lists said of the <c>CONNECT</c> host; advisory means nothing is blocked.</param>
    /// <param name="leftover">Bytes that arrived in the same read as the <c>CONNECT</c> request.</param>
    public ConnectTunnelInspector(EgressPolicySnapshot snapshot, INetworkLogRecorder log, EgressProxy.ProxyRequest request, NetworkDecision decision, ReadOnlySpan<byte> leftover)
    {
        _snapshot = snapshot;
        _log = log;
        _request = request;
        _decision = decision;
        _leftover = leftover.ToArray();
        _hostIsAddress = EgressDestinationGuard.TryParseLiteral(request.Host, out _);
    }

    /// <summary>The tunnel this inspector sits in: it is also judged under a name found inside it and reset when the name is refused.</summary>
    public TunnelHandle Tunnel { get; } = new();

    /// <summary>The client-to-upstream copy of the tunnel: classify the first bytes, then pass everything on.</summary>
    public async Task CopyRequestAsync(NetworkStream client, NetworkStream upstream, CancellationToken ct, Action touch)
    {
        var buffer = new byte[Math.Max(_leftover.Length, 4096)];
        _leftover.CopyTo(buffer, 0);
        var filled = _leftover.Length;
        while (true)
        {
            // Not TLS: nothing to judge, what is held goes on.
            if (filled > 0 && !TlsClientHello.StartsHandshake(buffer.AsSpan(0, filled)))
                break;

            if (TlsClientHello.RecordLength(buffer.AsSpan(0, filled)) is { } length)
            {
                if (length > EgressProxy.MaxHeadBytes)
                {
                    await RefuseAsync(client, new Refusal(_request.Host, "TLS ClientHello is larger than the proxy reads"), ct).ConfigureAwait(false);
                    return;
                }
                if (filled >= length)
                {
                    if (Classify(TlsClientHello.ReadServerName(buffer.AsSpan(0, length))) is { } refusal)
                    {
                        await RefuseAsync(client, refusal, ct).ConfigureAwait(false);
                        return;
                    }
                    break;
                }
                if (buffer.Length < length)
                    Array.Resize(ref buffer, length);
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

    /// <summary>Why the tunnel must end, or null when the held bytes may go on.</summary>
    private Refusal? Classify(string? serverName)
    {
        if (serverName is null)
            return _hostIsAddress ? null : Mismatch("TLS ClientHello names no server");

        var name = EgressRules.NormalizeHost(serverName);
        if (_hostIsAddress)
            return JudgeName(name);
        return name == _request.Host ? null : Mismatch($"TLS name {name} differs from the host asked for");
    }

    /// <summary>A client sends no name for an address, so a name here is judged as if it had been asked for, and the tunnel is judged under it as well as the address.</summary>
    private Refusal? JudgeName(string name)
    {
        var decision = HostJudgement.Judge(_snapshot, _log, name, _request);
        if (decision == NetworkDecision.Blocked)
            return new Refusal(name, null, Logged: true);
        if (!_log.Record(name, _request.Port, decision, _request.AiProviderId, installer: _request.Installer, owner: _request.Owner))
            return new Refusal(name, "the connection could not be logged");
        Tunnel.AlsoJudgeAs(name);
        return null;
    }

    /// <summary>A mismatch ends the tunnel, except in monitor mode, where nothing is blocked and the row is advisory.</summary>
    private Refusal? Mismatch(string reason)
    {
        if (_decision != NetworkDecision.Advisory)
            return new Refusal(_request.Host, reason);
        _log.Record(_request.Host, _request.Port, NetworkDecision.Advisory, _request.AiProviderId, reason, _request.Installer, owner: _request.Owner);
        return null;
    }

    private async Task RefuseAsync(NetworkStream client, Refusal refusal, CancellationToken ct)
    {
        if (!refusal.Logged)
            _log.Record(refusal.Host, _request.Port, NetworkDecision.Blocked, _request.AiProviderId, refusal.Reason, _request.Installer, owner: _request.Owner);
        try
        {
            await client.WriteAsync(EgressProxy.TlsAccessDeniedAlert, ct).ConfigureAwait(false);
        }
        finally
        {
            Tunnel.Reset();
        }
    }
}
