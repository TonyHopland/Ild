using System.Text.Json;
using System.Text.Json.Nodes;

namespace ILD.Core.Services.Implementations.Adapters;

/// <summary>
/// Typed view over the free-form JSON blob stored on <c>AiProvider.Config</c>.
/// Mirrors <c>NodeConfig.Parse&lt;T&gt;</c>: a single tolerant parser keeps
/// string-keyed JSON lookups out of the adapters and the interactive-session
/// service, and gives the known config keys one source of truth. Blank values
/// are normalized to <c>null</c> so callers can use <c>?? fallback</c> uniformly.
/// </summary>
public sealed record AiProviderConfig
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };
    private static readonly AiProviderConfig Empty = new();

    public string? BinaryPath { get; init; }
    public string? Provider { get; init; }
    public string? Model { get; init; }
    public string? ApiKey { get; init; }
    public string? Api { get; init; }

    /// <summary>
    /// Raw JSON for the per-provider "Custom MCP servers (JSON)" field. Left as
    /// an opaque string here — <see cref="CustomMcpServers.Parse"/> turns it into
    /// normalized servers so a malformed value fails open rather than breaking
    /// the whole provider config parse.
    /// </summary>
    public string? CustomMcpServersJson { get; init; }

    /// <summary>Raw JSON of the opencode-only "Custom OpenCode config (JSON)" field; the adapter parses it fail-open.</summary>
    public string? OpencodeConfigJson { get; init; }

    public string? ExtraArgs { get; init; }

    /// <summary>Parse a provider config blob. Returns an empty config when the JSON is null, blank, or malformed.</summary>
    public static AiProviderConfig Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Empty;
        try
        {
            return (JsonSerializer.Deserialize<AiProviderConfig>(json, Options) ?? Empty).Normalized();
        }
        catch
        {
            return Empty;
        }
    }

    /// <summary>
    /// <paramref name="configJson"/> with <paramref name="value"/> under <paramref name="key"/>,
    /// preserving every other key of a well-formed JSON object (including secrets the UI never
    /// sees, such as an embedded <c>apiKey</c>). A null <paramref name="value"/> means the caller
    /// isn't managing the field, so the blob is returned unchanged. Every spelling of the key is
    /// replaced, since keys are read case-insensitively, and a blank value clears it. A blob that
    /// is malformed or not a JSON object can't be merged into, so it fails open to a fresh object
    /// holding just this key (mirroring <see cref="Parse"/>) — the only case where other keys are
    /// not carried over. The key is camelCase to match the shape <see cref="Parse"/> reads.
    /// </summary>
    public static string? WithField(string? configJson, string key, string? value)
    {
        if (value is null) return configJson;

        JsonObject obj;
        try
        {
            obj = (string.IsNullOrWhiteSpace(configJson)
                ? null
                : JsonNode.Parse(configJson) as JsonObject) ?? new JsonObject();
        }
        catch (JsonException)
        {
            obj = new JsonObject();
        }

        foreach (var spelling in obj.Select(p => p.Key).Where(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase)).ToList())
            obj.Remove(spelling);
        if (!string.IsNullOrWhiteSpace(value))
            obj[key] = value;

        return obj.Count == 0 ? null : obj.ToJsonString();
    }

    /// <summary>The configured binary path, or <paramref name="fallback"/> when none is set.</summary>
    public string BinaryPathOr(string fallback) => BinaryPath ?? fallback;

    private AiProviderConfig Normalized() => new()
    {
        BinaryPath = Blank(BinaryPath),
        Provider = Blank(Provider),
        Model = Blank(Model),
        ApiKey = Blank(ApiKey),
        Api = Blank(Api),
        CustomMcpServersJson = Blank(CustomMcpServersJson),
        OpencodeConfigJson = Blank(OpencodeConfigJson),
        ExtraArgs = Blank(ExtraArgs),
    };

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
