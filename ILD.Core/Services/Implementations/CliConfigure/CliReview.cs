using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Data.DTOs;
using ILD.Data.Entities;

namespace ILD.Core.Services.Implementations.CliConfigure;

/// <summary>The settings a CLI was opened with, as ILD held them then.</summary>
/// <param name="Model">The model a launch used.</param>
public sealed record SettingsAtOpen(string Model, string? Servers, string? Config)
{
    /// <param name="provider">The provider, or an agent merged over its provider.</param>
    public static SettingsAtOpen Of(AiProvider provider)
    {
        var config = AiProviderConfig.Parse(provider.Config);
        return new(AiAgentSettings.EffectiveModel(new AiAgent(), provider), config.CustomMcpServersJson, config.OpencodeConfigJson);
    }

    /// <summary>The settings <paramref name="changes"/> would write that no longer hold what they did when the CLI opened.</summary>
    public IReadOnlyList<string> ChangedSince(SettingsAtOpen now, CliChanges changes)
    {
        var moved = new List<string>();
        if (changes.Model is not null && now.Model != Model) moved.Add("the model");
        var servers = changes.Added.Count + changes.Changed.Count + changes.Removed.Count > 0;
        if (servers && !Same(now.Servers, Servers)) moved.Add("the MCP servers");
        if ((changes.ConfigPatch is not null || servers && Config?.Contains("\"mcp\"", StringComparison.Ordinal) == true) && !Same(now.Config, Config))
            moved.Add("the OpenCode config");
        return moved;
    }

    private static bool Same(string? a, string? b) => AiAgentSettings.Diff(a, b) is null && AiAgentSettings.Diff(b, a) is null;
}

/// <summary>What one CLI terminal changed, held until the user saves or discards it.</summary>
/// <param name="Changes">Null when the files could not be read, and <paramref name="Error"/> says why.</param>
/// <param name="Warnings">What the user should know before saving.</param>
/// <param name="InheritedModel">For an agent, the model it runs on with none of its own; null for a provider.</param>
public sealed record CliReview(
    Guid Id,
    CliChanges? Changes,
    SettingsAtOpen Opened,
    IReadOnlyList<string> Warnings,
    string? Error = null,
    string? InheritedModel = null)
{
    public const string Masked = "••••";

    private static readonly Regex Secret = new("key|token|secret|passw|auth|credential|cookie|bearer|header|env", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    /// <summary>The review as a client may see it: values that may be secret are masked.</summary>
    public CliReviewView View()
    {
        if (Changes is null) return new(Id, Error, null, [], [], [], Warnings);
        var servers = Changes.Added.Select(s => Server(s.Key, "added", s.Value))
            .Concat(Changes.Changed.Select(s => Server(s.Key, "changed", s.Value)))
            .Concat(Changes.Removed.Select(s => Server(s.Key, "removed", s.Value)))
            .OrderBy(s => s.Name, StringComparer.Ordinal)
            .ToList();
        // An agent saved without a model runs on its provider's, so that is what clearing it in the CLI comes to.
        var to = Changes.Model is { Length: 0 } && !string.IsNullOrEmpty(InheritedModel) ? InheritedModel : Changes.Model;
        var model = to is null || to == Opened.Model ? null : new CliModelChange(Opened.Model, to);
        IReadOnlyList<string> notKept = Changes.Model is { Length: 0 } && to == Opened.Model
            ? [.. Changes.NotKept, "clearing the model: an agent without one of its own runs on its provider's"]
            : Changes.NotKept;
        return new(Id, null, model, servers, ConfigChanges(Changes.ConfigPatch, "").ToList(), notKept, Warnings);
    }

    private static CliServerChange Server(string name, string change, JsonObject entry)
    {
        var args = (entry["args"] as JsonArray)?.Select(a => a?.ToString() ?? "").ToList() ?? [];
        return new CliServerChange(
            name, change,
            entry["command"]?.ToString(),
            MaskArguments(args),
            entry["url"] is { } url ? MaskUrl(url.ToString()) : null,
            (entry["env"] as JsonObject)?.Select(p => p.Key).ToList() ?? [],
            (entry["headers"] as JsonObject)?.Select(p => p.Key).ToList() ?? []);
    }

    // The value after a flag that names a secret, or the part after = of an argument that names one.
    private static List<string> MaskArguments(IReadOnlyList<string> args)
    {
        var shown = new List<string>();
        var next = false;
        foreach (var arg in args)
        {
            if (next && !arg.StartsWith('-'))
            {
                shown.Add(Masked);
                next = false;
                continue;
            }
            next = false;
            var split = arg.IndexOf('=');
            if (split > 0 && Secret.IsMatch(arg[..split])) shown.Add($"{arg[..split]}={Masked}");
            else if (arg.Contains("://", StringComparison.Ordinal)) shown.Add(MaskUrl(arg));
            else if (arg.Contains(' ') && Secret.IsMatch(arg)) shown.Add(Masked);
            else
            {
                shown.Add(arg);
                next = arg.StartsWith('-') && Secret.IsMatch(arg);
            }
        }
        return shown;
    }

    private static string MaskUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed)) return Masked;
        var user = parsed.UserInfo.Length > 0 ? Masked + "@" : "";
        var query = parsed.Query.Length > 0 ? "?" + Masked : "";
        return $"{parsed.Scheme}://{user}{parsed.Authority}{parsed.AbsolutePath}{query}";
    }

    private static IEnumerable<CliConfigChange> ConfigChanges(JsonObject? patch, string prefix)
    {
        foreach (var (key, value) in patch ?? [])
        {
            var path = prefix + key;
            if (value is JsonObject nested && nested.Count > 0)
                foreach (var change in ConfigChanges(nested, path + "."))
                    yield return change;
            else
                yield return new(path, value is null ? null : Secret.IsMatch(path) || value is JsonObject or JsonArray && Secret.IsMatch(value.ToJsonString()) ? Masked : value.ToJsonString());
        }
    }

    /// <summary>A line for each added or changed server whose command a run would not find.</summary>
    /// <param name="commands">The full paths of the executables a run has.</param>
    public static IEnumerable<string> CommandWarnings(CliChanges changes, IReadOnlySet<string> commands)
    {
        foreach (var (name, entry) in changes.Added.Concat(changes.Changed).OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            if (entry["command"]?.ToString() is not { } command || command == "npx") continue;
            var found = command.Contains('/') ? commands.Contains(command) : commands.Any(path => Path.GetFileName(path) == command);
            if (!found)
                yield return $"Runs may not have '{command}', the command of MCP server '{name}': they use another container, so what was installed here is not there.";
        }
    }
}

/// <summary>Writes a review's changes into ILD's own fields.</summary>
public static class CliSave
{
    /// <summary>
    /// The stored MCP or OpenCode value that is not a JSON object. A CLI would be opened without it, and saving over it
    /// would lose what the user wrote.
    /// </summary>
    public static SettingProblem? Unreadable(AiProvider provider, AiAgent? agent = null)
    {
        var defaults = AiProviderConfig.Parse(provider.Config);
        (string Field, string Name, string? Value, string Owner)[] settings =
        [
            (AiAgentSettings.McpServersKey, "Custom MCP servers", defaults.CustomMcpServersJson, provider.Name),
            (AiAgentSettings.OpencodeConfigKey, "Custom OpenCode config", defaults.OpencodeConfigJson, provider.Name),
            (AiAgentSettings.McpServersKey, "Custom MCP servers", agent?.CustomMcpServersJson, agent?.Name ?? ""),
            (AiAgentSettings.OpencodeConfigKey, "Custom OpenCode config", agent?.OpencodeConfigJson, agent?.Name ?? ""),
        ];
        foreach (var (field, name, value, owner) in settings)
            if (!string.IsNullOrWhiteSpace(value) && AiAgentSettings.ParseObject(value) is null)
                return new(field, $"{name} of '{owner}' cannot be read as a JSON object. Fix it first.");
        return null;
    }

    /// <summary>A picked model longer than a normal save takes, which would block editing what it was saved to.</summary>
    public static SettingProblem? ModelTooLong(CliChanges changes)
        => changes.Model is { Length: > AiAgent.MaxModelLength }
            ? new("model", $"The picked model's name is longer than the {AiAgent.MaxModelLength} characters ILD stores, so it cannot be saved.")
            : null;

    public static void ToProvider(CliChanges changes, AiProvider provider)
    {
        var current = AiProviderConfig.Parse(provider.Config);
        if (changes.Model is { } model)
        {
            provider.Model = model;
            // Pi takes a model from the config blob over the provider's.
            if (current.Model is not null) provider.Config = AiProviderConfig.WithField(provider.Config, "model", string.Empty);
        }
        if (ChangesServers(changes))
            provider.Config = AiProviderConfig.WithField(provider.Config, "customMcpServersJson", changes.ApplyServers(current.CustomMcpServersJson));
        if (ChangesConfig(changes, current.OpencodeConfigJson))
            provider.Config = AiProviderConfig.WithField(provider.Config, "opencodeConfigJson", changes.ApplyConfig(current.OpencodeConfigJson));
    }

    /// <summary>
    /// Stores on <paramref name="agent"/> only what differs from its provider, which is not changed: a value equal to the
    /// provider's stays inherited.
    /// </summary>
    public static void ToAgent(CliChanges changes, AiAgent agent, ExtraCliArgsRules rules)
    {
        var provider = agent.AiProvider!;
        var defaults = AiProviderConfig.Parse(provider.Config);
        var running = AiProviderConfig.Parse(AiAgentSettings.Merge(agent, rules).Config);
        if (changes.Model is { } model)
            agent.Model = model == AiAgentSettings.EffectiveModel(new AiAgent(), provider) ? null : AiAgentSettings.Own(model);
        if (ChangesServers(changes))
            agent.CustomMcpServersJson = AiAgentSettings.Diff(defaults.CustomMcpServersJson, changes.ApplyServers(running.CustomMcpServersJson));
        if (ChangesConfig(changes, running.OpencodeConfigJson))
            agent.OpencodeConfigJson = AiAgentSettings.Diff(defaults.OpencodeConfigJson, changes.ApplyConfig(running.OpencodeConfigJson));
    }

    private static bool ChangesServers(CliChanges changes) => changes.Added.Count + changes.Changed.Count + changes.Removed.Count > 0;

    private static bool ChangesConfig(CliChanges changes, string? config)
        => changes.ConfigPatch is not null || ChangesServers(changes) && config?.Contains("\"mcp\"", StringComparison.Ordinal) == true;
}

public sealed record CliModelChange(string From, string To);

/// <param name="Env">The names of the environment variables; their values are not shown.</param>
/// <param name="Headers">The names of the headers; their values are not shown.</param>
public sealed record CliServerChange(
    string Name, string Change, string? Command, IReadOnlyList<string> Args, string? Url, IReadOnlyList<string> Env, IReadOnlyList<string> Headers);

/// <param name="Value">The new value as JSON, masked when it may be secret; null when the entry is removed.</param>
public sealed record CliConfigChange(string Path, string? Value);

public sealed record CliReviewView(
    Guid Id,
    string? Error,
    CliModelChange? Model,
    IReadOnlyList<CliServerChange> Servers,
    IReadOnlyList<CliConfigChange> Config,
    IReadOnlyList<string> NotKept,
    IReadOnlyList<string> Warnings)
{
    public bool HasChanges => Model is not null || Servers.Count > 0 || Config.Count > 0;
}

/// <summary>What a CLI's settings are saved to. A provider's first agent has the provider's id, so the kind is part of it.</summary>
public readonly record struct CliTarget(bool IsAgent, Guid Id);

/// <summary>
/// The reviews waiting to be saved, one per provider or agent, in memory only: what they hold may be secret and is kept
/// for a short while.
/// </summary>
public sealed class CliReviewStore
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);
    private readonly ConcurrentDictionary<CliTarget, (Guid Session, CliReview? Review, DateTimeOffset Expires)> _reviews = new();

    /// <summary>Notes that a terminal is open for <paramref name="target"/>, dropping an earlier review of it.</summary>
    /// <returns>What names this terminal to <see cref="Complete"/> and <see cref="Abandon"/>.</returns>
    public Guid Begin(CliTarget target)
    {
        var session = Guid.NewGuid();
        _reviews[target] = (session, null, DateTimeOffset.MaxValue);
        return session;
    }

    /// <summary>Holds <paramref name="review"/>, unless a later terminal of the same target has taken over.</summary>
    public void Complete(CliTarget target, Guid session, CliReview review)
    {
        if (_reviews.TryGetValue(target, out var held) && held.Session == session)
            _reviews.TryUpdate(target, (session, review, DateTimeOffset.UtcNow + Lifetime), held);
    }

    /// <summary>Gives up a terminal that never started.</summary>
    public void Abandon(CliTarget target, Guid session)
    {
        if (_reviews.TryGetValue(target, out var held) && held.Session == session && held.Review is null)
            _reviews.TryRemove(KeyValuePair.Create(target, held));
    }

    /// <summary>The review of <paramref name="target"/>; <paramref name="pending"/> while its terminal is still open.</summary>
    public CliReview? Get(CliTarget target, out bool pending)
    {
        foreach (var expired in _reviews.Where(r => r.Value.Expires <= DateTimeOffset.UtcNow).ToList())
            _reviews.TryRemove(expired);
        pending = false;
        if (!_reviews.TryGetValue(target, out var held)) return null;
        pending = held.Review is null;
        return held.Review;
    }

    public void Remove(CliTarget target, Guid reviewId)
    {
        if (_reviews.TryGetValue(target, out var held) && held.Review?.Id == reviewId)
            _reviews.TryRemove(KeyValuePair.Create(target, held));
    }
}
