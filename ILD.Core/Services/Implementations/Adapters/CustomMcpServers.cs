using System.Text.Json;

namespace ILD.Core.Services.Implementations.Adapters;

/// <summary>
/// One custom MCP server attached to an AI provider through the per-provider
/// "Custom MCP servers (JSON)" config field, normalized for the adapters, each of
/// which formats it into its own native config shape. A server is either started
/// by the agent's CLI (<see cref="Command"/> holds the executable plus any inline argv
/// tokens, <see cref="Args"/> is appended after it, <see cref="Env"/> becomes its
/// environment) or reached over HTTP at <see cref="Url"/> with <see cref="Headers"/>,
/// in which case <see cref="Command"/> is empty. <see cref="CustomMcpServers.Parse"/>
/// drops any server that has neither.
/// </summary>
public sealed record CustomMcpServer(
    string Name,
    IReadOnlyList<string> Command,
    IReadOnlyList<string> Args,
    IReadOnlyDictionary<string, string> Env)
{
    public string? Url { get; init; }
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();
}

/// <summary>
/// Tolerant parser for the per-provider "Custom MCP servers (JSON)" blob.
/// Mirrors <see cref="AiProviderConfig.Parse"/>'s fail-open contract: malformed
/// or partially-malformed input never throws — it yields whatever well-formed
/// servers it can and silently skips the rest, so an AI node run is never taken
/// down by a bad config value.
///
/// Accepted shape is a JSON object mapping a server name to its definition:
/// <code>
/// {
///   "chrome-devtools": {
///     "command": ["npx", "-y", "chrome-devtools-mcp@latest", "--headless"],
///     "env": { "FOO": "bar" }
///   },
///   "docs": {
///     "url": "https://mcp.example.com/mcp",
///     "headers": { "Authorization": "Bearer …" }
///   }
/// }
/// </code>
/// <c>command</c> may be a string or an array of strings; <c>args</c> and
/// <c>env</c> are optional. <c>url</c> is an absolute http(s) address and
/// <c>headers</c> is optional; a server with a <c>command</c> ignores both.
/// <c>"type": "sse"</c> marks a transport ILD does not pass on.
/// </summary>
public static class CustomMcpServers
{
    /// <summary>
    /// The server name ILD reserves for its own MCP entry. A custom server with
    /// this name is skipped so it can never clobber the injected <c>ild</c> server.
    /// </summary>
    private const string ReservedIldName = "ild";

    /// <summary>
    /// Format a server as the entry Claude Code and Copilot take in their MCP config:
    /// <c>{ "command": "npx", "args": [argv…], "env": {…} }</c>, or
    /// <c>{ "type": "http", "url": …, "headers": {…} }</c> for a server with an address.
    /// Codex's launch file and agy's config hold the first form too. The server's first command
    /// token becomes <c>command</c> and the rest are prepended to its args.
    /// <c>args</c>/<c>env</c>/<c>headers</c> are omitted when empty.
    /// </summary>
    public static Dictionary<string, object?> BuildCustomMcpEntry(CustomMcpServer server)
    {
        if (server.Url is not null)
        {
            var http = new Dictionary<string, object?> { ["type"] = "http", ["url"] = server.Url };
            if (server.Headers.Count > 0)
                http["headers"] = server.Headers.ToDictionary(kv => kv.Key, kv => (object?)kv.Value);
            return http;
        }

        var args = new List<string>(server.Command.Skip(1));
        args.AddRange(server.Args);

        var entry = new Dictionary<string, object?>
        {
            ["command"] = server.Command[0],
        };

        if (args.Count > 0)
            entry["args"] = args.ToArray();

        if (server.Env.Count > 0)
            entry["env"] = server.Env.ToDictionary(kv => kv.Key, kv => (object?)kv.Value);

        return entry;
    }

    /// <summary>Parse the raw custom-MCP JSON into normalized servers. Never throws.</summary>
    public static IReadOnlyList<CustomMcpServer> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<CustomMcpServer>();

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch
        {
            return Array.Empty<CustomMcpServer>();
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return Array.Empty<CustomMcpServer>();

            var servers = new List<CustomMcpServer>();
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                var name = property.Name;
                if (string.IsNullOrWhiteSpace(name)
                    || string.Equals(name, ReservedIldName, StringComparison.OrdinalIgnoreCase))
                    continue;

                var server = ParseServer(name, property.Value);
                if (server != null)
                    servers.Add(server);
            }

            return servers;
        }
    }

    private static CustomMcpServer? ParseServer(string name, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return null;

        var command = ReadStringList(value, "command");
        if (command.Count > 0)
            return new CustomMcpServer(
                name, command, ReadStringList(value, "args"), ReadMap(value, "env"));

        // A server with neither has nothing to launch or reach — skip it rather than
        // emit a broken entry into the agent's config.
        if (ReadUrl(value) is not { } url) return null;

        // A line break or NUL cannot travel in a header, and a NUL would stop the launch that carries it.
        var headers = ReadMap(value, "headers")
            .Where(header => header.Key.Length > 0 && header.Value.AsSpan().IndexOfAny('\r', '\n', '\0') < 0)
            .ToDictionary(header => header.Key, header => header.Value);
        return new CustomMcpServer(name, [], [], new Dictionary<string, string>()) { Url = url, Headers = headers };
    }

    private static string? ReadUrl(JsonElement obj)
    {
        if (obj.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
            && string.Equals(type.GetString(), "sse", StringComparison.OrdinalIgnoreCase))
            return null;

        return obj.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String
            && Uri.TryCreate(url.GetString(), UriKind.Absolute, out var parsed)
            && (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps)
                ? url.GetString()
                : null;
    }

    /// <summary>Read a property that may be a single string or an array of strings.</summary>
    private static IReadOnlyList<string> ReadStringList(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var value))
            return Array.Empty<string>();

        if (value.ValueKind == JsonValueKind.String)
        {
            var single = value.GetString();
            return string.IsNullOrEmpty(single) ? Array.Empty<string>() : new[] { single };
        }

        if (value.ValueKind != JsonValueKind.Array)
            return Array.Empty<string>();

        var items = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) continue;
            var s = item.GetString();
            if (!string.IsNullOrEmpty(s)) items.Add(s);
        }
        return items;
    }

    private static IReadOnlyDictionary<string, string> ReadMap(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var map) || map.ValueKind != JsonValueKind.Object)
            return new Dictionary<string, string>();

        var result = new Dictionary<string, string>();
        foreach (var property in map.EnumerateObject())
        {
            // Coerce scalar values to their raw text so numeric/boolean
            // values survive; skip objects/arrays which have no text form.
            var v = property.Value.ValueKind switch
            {
                JsonValueKind.String => property.Value.GetString(),
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => property.Value.GetRawText(),
                _ => null,
            };
            if (v != null) result[property.Name] = v;
        }
        return result;
    }
}
