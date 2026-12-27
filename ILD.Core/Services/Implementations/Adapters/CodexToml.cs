using System.Globalization;
using System.Text.Json.Nodes;
using Tomlyn;
using Tomlyn.Model;

namespace ILD.Core.Services.Implementations.Adapters;

/// <summary>
/// Codex's <c>config.toml</c> as the JSON ILD keeps, both ways without loss. What JSON has no type for, a date, a time,
/// <c>inf</c> or <c>nan</c>, is held as <c>{"$toml": "&lt;the literal&gt;"}</c>, and a float keeps its decimal point.
/// </summary>
public static class CodexToml
{
    private const string Literal = "$toml";

    /// <exception cref="TomlException">The text is not TOML.</exception>
    public static JsonObject ToJson(string toml) => Object(TomlSerializer.Deserialize<TomlTable>(toml) ?? new TomlTable());

    /// <exception cref="InvalidOperationException">The settings hold a null, which TOML has no way to write.</exception>
    public static string FromJson(JsonObject settings) => TomlSerializer.Serialize(Table(settings));

    private static JsonObject Object(TomlTable table)
        => new(table.Select(p => KeyValuePair.Create<string, JsonNode?>(p.Key, Node(p.Value))));

    private static JsonNode Node(object value) => value switch
    {
        TomlTable table => Object(table),
        TomlTableArray tables => new JsonArray(tables.Select(t => (JsonNode)Object(t)).ToArray()),
        TomlArray array => new JsonArray(array.Select(item => Node(item!)).ToArray()),
        string text => JsonValue.Create(text),
        bool flag => JsonValue.Create(flag),
        long number => JsonValue.Create(number),
        double number when double.IsFinite(number) => JsonNode.Parse(Float(number))!,
        double number => Tagged(double.IsNaN(number) ? "nan" : number > 0 ? "inf" : "-inf"),
        _ => Tagged(value.ToString()!),
    };

    private static string Float(double number)
    {
        var text = number.ToString("R", CultureInfo.InvariantCulture);
        return text.AsSpan().IndexOfAny('.', 'E') < 0 ? text + ".0" : text;
    }

    private static JsonObject Tagged(string literal) => new() { [Literal] = literal };

    private static TomlTable Table(JsonObject settings)
    {
        var table = new TomlTable();
        foreach (var (key, value) in settings)
            table[key] = Value(value, inList: false);
        return table;
    }

    // TOML has a form of its own for a list of tables under a key, and none inside another list.
    private static object Value(JsonNode? node, bool inList)
    {
        switch (node)
        {
            case JsonObject obj when obj.Count == 1 && obj[Literal] is JsonValue tagged && tagged.TryGetValue<string>(out var literal):
                return Parsed(literal);
            case JsonObject obj:
                return Table(obj);
            case JsonArray array when !inList && array.Count > 0 && array.All(item => item is JsonObject o && !o.ContainsKey(Literal)):
                var tables = new TomlTableArray();
                foreach (var item in array) tables.Add(Table((JsonObject)item!));
                return tables;
            case JsonArray array:
                var list = new TomlArray();
                foreach (var item in array) list.Add(Value(item, inList: true));
                return list;
            case JsonValue value when value.TryGetValue<string>(out var text):
                return text;
            case JsonValue value when value.TryGetValue<bool>(out var flag):
                return flag;
            case JsonValue value:
                var raw = value.ToJsonString();
                return raw.AsSpan().IndexOfAny('.', 'e', 'E') < 0 && long.TryParse(raw, CultureInfo.InvariantCulture, out var whole)
                    // Each boxed as itself: unboxed, the long would become a double and be written as a float.
                    ? (object)whole
                    : double.Parse(raw, CultureInfo.InvariantCulture);
            default:
                throw new InvalidOperationException("Codex's settings are written as TOML, which has no null.");
        }
    }

    private static object Parsed(string literal)
    {
        try
        {
            if (TomlSerializer.Deserialize<TomlTable>("v = " + literal) is { Count: 1 } table) return table["v"];
        }
        catch (TomlException) { }
        throw new InvalidOperationException($"'{literal}' is not a TOML value.");
    }
}
