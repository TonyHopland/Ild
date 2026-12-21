using ILD.Data.Enums;

namespace ILD.Core.Services.Implementations.Network;

/// <summary>
/// The judgement the proxy passes on a host it has learned: a pattern is refused as malformed, anything else is asked of the
/// policy, and a refusal is recorded as a Blocked row under that host. <see cref="EgressProxy"/> judges a <c>CONNECT</c> or
/// <c>Host</c> host with it, and <see cref="ConnectTunnelInspector"/> the server name found inside a tunnel to an IP literal.
/// </summary>
internal static class HostJudgement
{
    public const string MalformedReason = "malformed host name";

    /// <summary>A host written as a suffix pattern names no machine: recorded as blocked, and true.</summary>
    public static bool RefuseMalformed(INetworkLogRecorder log, string host, EgressProxy.ProxyRequest request)
    {
        if (!EgressRules.LooksLikePattern(host)) return false;
        log.Record(host, request.Port, NetworkDecision.Blocked, request.AiProviderId, MalformedReason, request.Installer, owner: request.Owner);
        return true;
    }

    /// <summary>What the mode and lists say of <paramref name="host"/> for this request's scope; a Blocked answer is recorded.</summary>
    public static NetworkDecision Judge(EgressPolicySnapshot snapshot, INetworkLogRecorder log, string host, EgressProxy.ProxyRequest request)
    {
        if (RefuseMalformed(log, host, request)) return NetworkDecision.Blocked;
        var decision = snapshot.Decide(host, request.AiProviderId, installer: request.Installer);
        if (decision == NetworkDecision.Blocked)
            log.Record(host, request.Port, decision, request.AiProviderId, installer: request.Installer, owner: request.Owner);
        return decision;
    }
}
