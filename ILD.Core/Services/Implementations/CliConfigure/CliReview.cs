using System.Collections.Concurrent;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Data.DTOs;
using ILD.Data.Entities;

namespace ILD.Core.Services.Implementations.CliConfigure;

/// <summary>The settings a CLI was opened with, as ILD held them then.</summary>
public sealed record SettingsAtOpen(JsonObject Settings)
{
    /// <param name="provider">The provider, or an agent merged over its provider.</param>
    public static SettingsAtOpen Of(AiProvider provider) => new(CliSettingsJson.Parse(provider.Settings));

    /// <summary>The settings <paramref name="changes"/> would write that no longer hold what they did when the CLI opened.</summary>
    public IReadOnlyList<string> ChangedSince(SettingsAtOpen now, CliChanges changes)
    {
        var moved = new List<string>();
        Compare(changes.Patch, Settings, now.Settings, "");
        return moved;

        void Compare(JsonObject patch, JsonObject? then, JsonObject? today, string prefix)
        {
            foreach (var (key, value) in patch)
            {
                var (before, after) = (then?[key], today?[key]);
                if (value is JsonObject nested && before is JsonObject a && after is JsonObject b)
                    Compare(nested, a, b, $"{prefix}{key}.");
                else if (!JsonNode.DeepEquals(before, after))
                    moved.Add(prefix + key);
            }
        }
    }
}

/// <summary>What one CLI terminal changed, held until the user saves or discards it.</summary>
/// <param name="Changes">Null when the files could not be read, and <paramref name="Error"/> says why.</param>
/// <param name="Warnings">What the user should know before saving.</param>
public sealed record CliReview(
    Guid Id,
    CliChanges? Changes,
    SettingsAtOpen Opened,
    IReadOnlyList<string> Warnings,
    string? Error = null)
{
    public const string Masked = "••••";

    private static readonly Regex Secret = new("key|token|secret|passw|auth|credential|cookie|bearer|header|env", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The review as a client may see it: values that may be secret are masked.</summary>
    public CliReviewView View()
    {
        if (Changes is null) return new(Id, Error, [], [], Warnings);
        var serversPath = CliSettingsJson.ServersPath(Changes.ProviderType);
        var changes = new List<CliSettingChange>();
        Compare([], Changes.Before, Changes.After);
        var notKept = Changes.NotKept
            .Select(n => new CliNotKeptView(n.Name, n.Reason, n.Value is null ? null : Shown([n.Name], n.Value)))
            .ToList();
        return new(Id, null, changes, notKept, Warnings);

        void Compare(string[] path, JsonObject before, JsonObject after)
        {
            foreach (var key in before.Select(p => p.Key).Union(after.Select(p => p.Key)).Order(StringComparer.Ordinal))
            {
                string[] at = [.. path, key];
                var (wasThere, isThere) = (before.TryGetPropertyValue(key, out var old), after.TryGetPropertyValue(key, out var now));
                if (wasThere && isThere && JsonNode.DeepEquals(old, now)) continue;
                // Down to each server, so adding the first one lists it rather than the whole map.
                var holdsServers = serversPath.Take(at.Length).SequenceEqual(at) && (old is JsonObject || now is JsonObject);
                if (holdsServers || old is JsonObject && now is JsonObject)
                {
                    Compare(at, old as JsonObject ?? [], now as JsonObject ?? []);
                    continue;
                }
                changes.Add(new(
                    string.Join('.', at),
                    !wasThere ? "added" : !isThere ? "removed" : "changed",
                    wasThere ? Shown(Judged(at), old) : null,
                    isThere ? Shown(Judged(at), now) : null));
            }
        }

        // A server's name says nothing about its values: "auth-server" has a command like any other.
        string[] Judged(string[] path)
            => path.Length > serversPath.Length && path[..serversPath.Length].SequenceEqual(serversPath)
                ? [.. path[..serversPath.Length], .. path[(serversPath.Length + 1)..]]
                : path;
    }

    private static string Shown(string[] path, JsonNode? value)
    {
        var masked = Mask(path, value);
        return masked is JsonValue text && text.TryGetValue<string>(out var plain)
            ? plain
            : masked?.ToJsonString(Indented) ?? "null";
    }

    private static JsonNode? Mask(string[] path, JsonNode? node)
    {
        if (node is JsonObject obj)
            return new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, Mask([.. path, p.Key], p.Value))));
        var secret = Secret.IsMatch(string.Join('.', path));
        if (node is JsonArray array)
        {
            if (array.All(item => item is JsonValue v && v.TryGetValue<string>(out _)))
            {
                var strings = array.Select(item => item!.GetValue<string>()).ToList();
                return new JsonArray((secret ? strings.Select(_ => Masked) : MaskArguments(strings)).Select(s => (JsonNode)s).ToArray());
            }
            return new JsonArray(array.Select(item => Mask(path, item)).ToArray());
        }
        if (node is null) return null;
        if (secret) return Masked;
        if (node is not JsonValue value || !value.TryGetValue<string>(out var text)) return node.DeepClone();
        return MaskText(text);
    }

    // A command line that names a secret is masked whole; an address, alone or inside one, loses its login and query.
    private static string MaskText(string text)
    {
        if (!text.Any(char.IsWhiteSpace))
            return text.Contains("://", StringComparison.Ordinal) ? MaskUrl(text) : text;
        return Secret.IsMatch(text) ? Masked : AddressSecrets.Replace(text, Masked);
    }

    private static readonly Regex AddressSecrets = new(
        @"(?<=://)[^\s/?#'""]*(?=@)|(?<=://[^\s?'""]*\?)[^\s'""]+", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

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
            else
            {
                shown.Add(MaskText(arg));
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

    /// <summary>A line for each added or changed server whose command a run would not find.</summary>
    /// <param name="commands">The full paths of the executables a run has.</param>
    public static IEnumerable<string> CommandWarnings(CliChanges changes, IReadOnlySet<string> commands)
    {
        var before = CliSettingsJson.Servers(changes.ProviderType, changes.Before);
        foreach (var (name, entry) in CliSettingsJson.Servers(changes.ProviderType, changes.After).OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            if (JsonNode.DeepEquals(before[name], entry)) continue;
            var named = entry?["command"];
            var command = CliSettingsJson.Text(named is JsonArray { Count: > 0 } argv ? argv[0] : named);
            if (command is null || command == "npx") continue;
            var found = command.Contains('/') ? commands.Contains(command) : commands.Any(path => Path.GetFileName(path) == command);
            if (!found)
                yield return $"Runs may not have '{MaskText(command)}', the command of MCP server '{name}': they use another container, so what was installed here is not there.";
        }
    }
}

/// <summary>Writes a review's changes into the stored settings.</summary>
public static class CliSave
{
    /// <summary>
    /// The stored setting that could not be converted. A CLI would be opened without it, and saving over it would lose
    /// what the user wrote.
    /// </summary>
    public static SettingProblem? Unreadable(AiProvider provider, AiAgent? agent = null)
        => LaunchRefusal.Of(provider, agent) is { } refused
            ? new(AiAgentSettings.SettingsKey, refused)
            : NotConverted(provider, agent);

    /// <summary>As <see cref="Unreadable"/> for a move, which starts nothing: only what would be lost or cannot be read stops it.</summary>
    public static SettingProblem? UnreadableForMove(AiProvider provider, AiAgent? agent = null)
        => LaunchRefusal.CannotRead(provider, agent) is { } unread
            ? new(AiAgentSettings.SettingsKey, unread)
            : NotConverted(provider, agent);

    private static SettingProblem? NotConverted(AiProvider provider, AiAgent? agent)
    {
        var owner = LegacySettingsConversion.Problem(provider) is not null ? provider.Name
            : agent is not null && LegacySettingsConversion.Problem(agent) is not null ? agent.Name
            : null;
        return owner is null
            ? null
            : new(AiAgentSettings.SettingsKey, $"A setting of '{owner}' could not be converted when ILD was updated. Edit it, add what you need to its settings and save first.");
    }

    // Makes only the changes the CLI made, down to each one: what is stored can hold more than the CLI was given, such as
    // another provider's entries, so an object it emptied is not removed with whatever else it holds.
    private static void Apply(JsonObject target, JsonObject before, JsonObject after)
    {
        foreach (var key in before.Select(p => p.Key).Union(after.Select(p => p.Key)).ToList())
        {
            var (was, now) = (before[key], after[key]);
            if (JsonNode.DeepEquals(was, now)) continue;
            if (now is JsonObject to && was is null or JsonObject)
            {
                if (target[key] is not JsonObject held) target[key] = held = new JsonObject();
                Apply(held, was as JsonObject ?? [], to);
            }
            else if (now is not null)
                target[key] = now.DeepClone();
            else if (was is JsonObject had && target[key] is JsonObject held)
            {
                Apply(held, had, []);
                if (held.Count == 0) target.Remove(key);
            }
            else
                target.Remove(key);
        }
    }

    public static void ToProvider(CliChanges changes, AiProvider provider)
    {
        var settings = CliSettingsJson.Parse(provider.Settings);
        Apply(settings, changes.Before, changes.After);
        provider.Settings = CliSettingsJson.Serialize(settings);
    }

    /// <summary>
    /// Stores on <paramref name="agent"/> only what differs from its provider, which is not changed: a value equal to the
    /// provider's stays inherited.
    /// </summary>
    public static void ToAgent(CliChanges changes, AiAgent agent)
    {
        var provider = agent.AiProvider!;
        var wanted = AiAgentSettings.MergedSettings(provider, agent);
        Apply(wanted, changes.Before, changes.After);
        agent.Settings = AiAgentSettings.Diff(provider.Settings, wanted.ToJsonString());
    }
}

/// <param name="Path">The setting's keys, joined by dots.</param>
/// <param name="Change"><c>added</c>, <c>changed</c> or <c>removed</c>.</param>
/// <param name="Old">What it held, masked when it may be secret; null for an added one.</param>
/// <param name="New">What it holds now, masked likewise; null for a removed one.</param>
public sealed record CliSettingChange(string Path, string Change, string? Old, string? New);

public sealed record CliNotKeptView(string Name, string Reason, string? Value);

public sealed record CliReviewView(
    Guid Id,
    string? Error,
    IReadOnlyList<CliSettingChange> Changes,
    IReadOnlyList<CliNotKeptView> NotKept,
    IReadOnlyList<string> Warnings)
{
    public bool HasChanges => Changes.Count > 0;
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
