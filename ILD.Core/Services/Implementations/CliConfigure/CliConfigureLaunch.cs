using System.Text.Json.Nodes;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Implementations.ModelGateway;
using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using ILD.Data.Entities;

namespace ILD.Core.Services.Implementations.CliConfigure;

/// <param name="Models">What an OpenCode or Pi provider's server lists.</param>
/// <param name="StoredLogins">The login files the CLI reads itself, by name relative to the home.</param>
public sealed record CliLaunchRequest(
    AiProvider Provider,
    string Home,
    ModelGatewayLease? Gateway,
    int? TlsPort,
    string? CaPem,
    IReadOnlyList<string> Models,
    IReadOnlyDictionary<string, string> StoredLogins,
    IReadOnlyList<string> ExtraArgs);

/// <summary>
/// A CLI opened to change its settings: a normal session, with the provider's settings in its own files rather than on
/// its command line, so what the user changes there is what the files say afterwards.
/// </summary>
/// <param name="Files">What to write into the home before the CLI starts, by name relative to it.</param>
/// <param name="ReadOnlyFiles">Those of <paramref name="Files"/> the CLI may read and not change: the logins, as a run has them.</param>
/// <param name="Baseline">What those files say, to measure changes from.</param>
/// <param name="Environment">A null value unsets.</param>
public sealed record CliConfigureLaunch(
    CliFormat Format,
    CliContext Context,
    IReadOnlyDictionary<string, string> Files,
    IReadOnlyCollection<string> ReadOnlyFiles,
    CliSettings Baseline,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string?> Environment)
{
    /// <param name="adapter">The provider's, which adds what its CLI needs.</param>
    public static CliConfigureLaunch Build(CliLaunchRequest request, IAgentAdapter adapter)
    {
        var provider = request.Provider;
        var config = AiProviderConfig.Parse(provider.Config);
        var type = provider.Type.ToLowerInvariant();
        var home = request.Home.TrimEnd('/');
        var format = CliFormat.For(type);
        var absoluteUrl = Uri.TryCreate(provider.BaseUrl, UriKind.Absolute, out _);
        var settings = CliSettingsJson.WithoutIldOwned(provider, CliSettingsJson.Parse(provider.Settings));
        var model = AiAgentSettings.Own(CliSettingsJson.Model(provider, settings));
        var context = new CliContext(home, CliSettingsJson.ModelProvider(provider));

        var baseUrl = !absoluteUrl ? null : request.Gateway?.UrlFor(GatewayRoutes.Upstream) ?? provider.BaseUrl;
        var apiKey = request.Gateway?.Token ?? ModelCredentialSource.UpstreamKey(provider);
        var seed = new CliSeed(
            settings,
            type is "opencode" or "pi" ? baseUrl : null,
            apiKey,
            model is null ? request.Models : [.. request.Models.Prepend(model).Distinct(StringComparer.Ordinal)],
            config.Api ?? "openai-completions",
            provider.Name);

        var files = new Dictionary<string, string>(format.Write(seed, context), StringComparer.Ordinal);
        var baseline = format.Read(files.Where(f => format.Files.Contains(f.Key)).ToDictionary(), context);
        var terminal = new SettingsTerminal(provider, home, request.Gateway, request.TlsPort, request.CaPem, apiKey) { Files = files };
        terminal.Environment["HOME"] = home;
        foreach (var argument in request.ExtraArgs) terminal.Start.ArgumentList.Add(argument);
        adapter.PrepareSettingsTerminal(terminal);
        foreach (var (name, content) in request.StoredLogins) files[name] = content;

        return new CliConfigureLaunch(
            format, context, files, request.StoredLogins.Keys.ToList(), baseline, terminal.Start.ArgumentList.ToList(), terminal.Environment.AsReadOnly());
    }
}
