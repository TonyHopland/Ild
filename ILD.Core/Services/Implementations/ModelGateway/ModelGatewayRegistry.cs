using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using ILD.Data.DTOs;

namespace ILD.Core.Services.Implementations.ModelGateway;

public enum GatewayTokenState
{
    Unknown,
    Active,
    Ended,
}

/// <summary>What a run token is bound to.</summary>
public sealed record GatewayGrant(Guid ProviderId, Guid OwnerId, bool Chat = false);

/// <summary>
/// The per-run tokens of the model gateway (ADR-0031). A token is minted when an agent execution
/// starts and ended when it finishes or ILD restarts, so a token that leaks out of a run is dead
/// the moment the run is.
/// </summary>
public interface IModelGatewayRegistry
{
    /// <param name="providerId">The provider whose credential the token may use.</param>
    /// <param name="ownerId">The loop run or chat session the token belongs to.</param>
    /// <param name="apiUrl">ILD's own address as the agent reaches it.</param>
    /// <param name="chat">The owner is a chat session, not a loop run.</param>
    ModelGatewayLease Open(Guid providerId, Guid ownerId, string apiUrl, bool chat = false);

    /// <summary>Looks up the token a request presented, as a bare token or the GitHub-shaped placeholder.</summary>
    GatewayTokenState Lookup(string? presented, out GatewayGrant? grant);
}

public sealed class ModelGatewayRegistry : IModelGatewayRegistry
{
    public const string TokenPrefix = "ildgw_";
    private static readonly TimeSpan EndedRetention = TimeSpan.FromHours(1);

    private sealed class Entry(GatewayGrant grant)
    {
        public GatewayGrant Grant { get; } = grant;
        public DateTime? EndedAt { get; set; }
    }

    private readonly ConcurrentDictionary<string, Entry> _entries = new();
    private readonly TimeProvider _clock;

    public ModelGatewayRegistry(TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
    }

    public ModelGatewayLease Open(Guid providerId, Guid ownerId, string apiUrl, bool chat = false)
    {
        Prune();
        var token = TokenPrefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
        var key = KeyOf(token);
        var entry = new Entry(new GatewayGrant(providerId, ownerId, chat));
        _entries[key] = entry;
        return new ModelGatewayLease(token, apiUrl.TrimEnd('/') + "/gateway", () => entry.EndedAt = _clock.GetUtcNow().UtcDateTime);
    }

    public GatewayTokenState Lookup(string? presented, out GatewayGrant? grant)
    {
        grant = null;
        if (string.IsNullOrEmpty(presented)) return GatewayTokenState.Unknown;
        var token = presented.StartsWith("gho_" + TokenPrefix, StringComparison.Ordinal) ? presented[4..] : presented;
        if (!token.StartsWith(TokenPrefix, StringComparison.Ordinal)) return GatewayTokenState.Unknown;
        if (!_entries.TryGetValue(KeyOf(token), out var entry)) return GatewayTokenState.Unknown;
        if (entry.EndedAt is not null) return GatewayTokenState.Ended;
        grant = entry.Grant;
        return GatewayTokenState.Active;
    }

    private void Prune()
    {
        var cutoff = _clock.GetUtcNow().UtcDateTime - EndedRetention;
        foreach (var (key, entry) in _entries)
            if (entry.EndedAt is { } ended && ended < cutoff)
                _entries.TryRemove(key, out _);
    }

    private static string KeyOf(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
