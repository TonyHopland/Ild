using System.Diagnostics;
using ILD.Data.DTOs;
using ILD.Data.Entities;

namespace ILD.Core.Services.Implementations.CliConfigure;

/// <summary>A launch of a CLI to change its settings, for its adapter to add what the CLI needs.</summary>
/// <param name="Provider">The provider with the settings to load: merged with its agent's own for an agent.</param>
/// <param name="Home">The throwaway home, as the CLI sees it.</param>
/// <param name="Gateway">Null when the CLI reaches its model with no credential of ILD's.</param>
/// <param name="TlsPort">The port of the gateway's HTTPS listener, which Copilot needs.</param>
/// <param name="CaPem">That listener's certificate.</param>
/// <param name="ModelKey">What OpenCode and Pi call their model with: the gateway's placeholder, or the provider's own key.</param>
public sealed record SettingsTerminal(
    AiProvider Provider,
    string Home,
    ModelGatewayLease? Gateway,
    int? TlsPort,
    string? CaPem,
    string? ModelKey)
{
    /// <summary>Holds the provider's extra arguments; the CLI's own go around them.</summary>
    public ProcessStartInfo Start { get; init; } = new();

    /// <summary>A null value unsets.</summary>
    public IDictionary<string, string?> Environment { get; init; } = new Dictionary<string, string?>(StringComparer.Ordinal);

    /// <summary>What the home holds before the CLI starts, by name relative to it: the settings are there already.</summary>
    public IDictionary<string, string> Files { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
}
