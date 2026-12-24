using System.Text.Json;
using System.Text.Json.Nodes;
using ILD.Data;
using ILD.Data.DTOs;

namespace ILD.Core.Services.Implementations;

/// <summary>
/// The result of a scoped (or full-document) edit against a live
/// <c>ild-loop-template/v2</c> document. This is the synchronous ack every loop
/// edit surface returns (loop editor context, ADR-0011): the agent learns
/// <em>now</em> whether its edit landed instead of re-reading the loop next turn.
///
/// <para>
/// Exactly one of three terminal states holds:
/// <list type="bullet">
///   <item><b>Applied</b> — the mutation matched and the resulting document
///         passed graph validation. <see cref="Document"/> is the new document;
///         the caller pushes it to the canvas and stashes it.</item>
///   <item><b>Match error</b> — a string-replace surface found zero or multiple
///         occurrences, or a structural problem (unknown node/field). <see cref="Error"/>
///         explains it, <see cref="Document"/> is null, nothing changes.</item>
///   <item><b>Invalid</b> — the mutation matched but the resulting graph failed
///         <see cref="LoopTemplateValidator"/>. <see cref="ValidationErrors"/> is
///         non-empty, <see cref="Document"/> is null, the canvas is left untouched.</item>
/// </list>
/// </para>
/// </summary>
public sealed record LoopEditResult(
    bool Applied,
    int MatchCount,
    IReadOnlyList<string> ValidationErrors,
    string? Document,
    string? Error,
    string? Summary)
{
    public static LoopEditResult MatchFailure(int matchCount, string error) =>
        new(false, matchCount, Array.Empty<string>(), null, error, null);

    public static LoopEditResult Invalid(int matchCount, IReadOnlyList<string> validationErrors) =>
        new(false, matchCount, validationErrors, null, null, null);

    public static LoopEditResult Success(int matchCount, string document, string summary) =>
        new(true, matchCount, Array.Empty<string>(), document, null, summary);
}

/// <summary>
/// Why an Edit List stopped: the first edit that did not land, at
/// <see cref="Index"/>, with the members that name it and its edit's own message.
/// </summary>
public sealed record LoopEditListFailure(int Index, string? Op, string? NodeId, string? Field, string Message);

/// <summary>
/// What an Edit List produced: the final document text when every edit landed,
/// else the first failure. The graph is not validated.
/// </summary>
public sealed record LoopEditListResult(string? Document, LoopEditListFailure? Failure);

/// <summary>
/// What a scoped edit's apply step produced: the edited document, parsed for a
/// field edit (<see cref="Root"/>) or as text for a raw edit (<see cref="Text"/>),
/// or why the edit did not land, in the words the public edit reports. An apply
/// step never validates the graph.
/// </summary>
internal sealed record LoopEditApplication(int MatchCount, JsonNode? Root, string? Text, string? Error)
{
    public static LoopEditApplication Failed(int matchCount, string error) => new(matchCount, null, null, error);

    public static LoopEditApplication Landed(int matchCount, JsonNode root) => new(matchCount, root, null, null);

    public static LoopEditApplication Landed(int matchCount, string text) => new(matchCount, null, text, null);
}

/// <summary>
/// A loop document after <see cref="LoopDocumentEditor.Check(string, Func{LoopTemplateGraph, string?}?)"/>:
/// the document as upgraded, and either its graph with every rule it breaks, its
/// graph with why the caller's own checks refused it, or why its graph could not
/// be read.
/// </summary>
internal sealed record LoopDocumentCheck(
    string Document,
    LoopTemplateGraph? Graph,
    string? ParseError,
    string? Refusal,
    IReadOnlyList<string> ValidationErrors);

/// <summary>
/// Targeted, in-place edits over a live <c>ild-loop-template/v2</c> document
/// (loop editor context, ADR-0011). Purpose: let an agent change one node's prompt
/// or one substring of the raw JSON <em>without</em> re-serializing the whole
/// document, which used to corrupt unrelated nodes and gave no validation ack.
///
/// <para>
/// Every mutating operation is stateless and pure: it takes the current document
/// text and returns a <see cref="LoopEditResult"/>. String-replace surfaces
/// (<see cref="EditNodeField"/>, <see cref="EditFile"/>) require a <b>unique</b>
/// match — zero or multiple matches change nothing and report why — so an edit can
/// never silently hit the wrong occurrence. Field edits operate on the
/// <em>decoded</em> string value: the agent never handles JSON string escaping, the
/// re-encode is done here. Every successful mutation is re-validated through
/// <see cref="LoopTemplateValidator"/> before it is returned, so an edit that would
/// break the graph is rejected up front and the canvas stays as it was.
/// </para>
///
/// This class is the single engine behind both <c>LoopTools</c> (MCP, which every
/// adapter reaches) and <c>AgentCurrentLoopController</c> — the surfaces ADR-0009 requires to
/// stay in lockstep.
/// </summary>
public static class LoopDocumentEditor
{
    private static readonly JsonSerializerOptions GraphParseOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };

    private static readonly JsonSerializerOptions OutputOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    /// <summary>The refusal for a blank field name.</summary>
    public const string FieldRequired = "field is required.";

    /// <summary>The ops an Edit List edit names, one per scoped edit.</summary>
    public const string EditNodeFieldOp = "editNodeField", SetNodeFieldOp = "setNodeField", EditFileOp = "editFile";

    /// <summary>
    /// Return one node's <c>{ id, type, label, config }</c> as indented JSON. The
    /// config's prompt/text fields are ordinary nested JSON strings, so they come
    /// back decoded (a single JSON layer) — the agent reads real text and never has
    /// to unescape a stringified blob. Returns a null document with an error when
    /// the document is unparseable or the node is unknown.
    /// </summary>
    public static (bool Found, string? NodeJson, string? Error) GetNode(string document, string nodeId)
    {
        if (!TryParseRoot(document, out var root, out var parseError))
            return (false, null, parseError);

        var node = FindNode(root, nodeId);
        if (node == null)
            return (false, null, $"No node with id '{nodeId}' exists in the current loop.");

        return (true, node.ToJsonString(OutputOptions), null);
    }

    /// <summary>
    /// Replace a unique occurrence of <paramref name="oldString"/> inside a node
    /// config field's <em>decoded</em> text with <paramref name="newString"/>, then
    /// re-encode the field back into the document. This is the primary fix for
    /// prompt-only edits: the model works on plain text and the server owns the JSON
    /// escaping. Zero or multiple matches change nothing.
    /// </summary>
    public static LoopEditResult EditNodeField(
        string document, string nodeId, string field, string oldString, string newString)
        => Validate(ApplyEditNodeField(document, nodeId, field, oldString, newString), $"Edited field '{field}' on node '{nodeId}'.");

    /// <summary>The apply step of <see cref="EditNodeField"/>: the edit without graph validation.</summary>
    internal static LoopEditApplication ApplyEditNodeField(
        string document, string nodeId, string field, string oldString, string newString)
    {
        if (string.IsNullOrEmpty(oldString))
            return LoopEditApplication.Failed(0, "old_string must not be empty.");

        if (!TryResolveField(document, nodeId, field, out var root, out var config, out var current, out var error))
            return LoopEditApplication.Failed(0, error!);

        if (current is not JsonValue value || value.GetValueKind() != JsonValueKind.String)
            return LoopEditApplication.Failed(0,
                $"Field '{field}' on node '{nodeId}' is not a text field; use set_loop_node_field to overwrite it or edit_loop_file for structural changes.");

        var text = value.GetValue<string>();
        var count = CountOccurrences(text, oldString);
        if (count == 0)
            return LoopEditApplication.Failed(0,
                $"old_string was not found in field '{field}' of node '{nodeId}'; no change made.");
        if (count > 1)
            return LoopEditApplication.Failed(count,
                $"old_string matches {count} times in field '{field}' of node '{nodeId}'; make it unique (include surrounding context). No change made.");

        config![field] = JsonValue.Create(ReplaceOnce(text, oldString, newString));
        return LoopEditApplication.Landed(1, root!);
    }

    /// <summary>
    /// Config fields that hold a JSON array rather than text. <see cref="SetNodeField"/>
    /// parses the value it is given for these, so an agent can replace a node's
    /// outputs, rules, cases, tool list or Set Variable assignments in one call.
    /// </summary>
    private static readonly HashSet<string> StructuredFields =
        new(StringComparer.Ordinal) { "outputs", "matchRules", "cases", "toolAllowlist", "assignments" };

    /// <summary>
    /// Overwrite a node config field wholesale with <paramref name="value"/> (the
    /// intentional replace-all path). The field is created if absent. A text field
    /// stores the value as plain text and the server owns the JSON encoding; a
    /// structured field (<see cref="StructuredFields"/>) takes the value as a JSON
    /// array and refuses anything else, changing nothing.
    /// </summary>
    public static LoopEditResult SetNodeField(string document, string nodeId, string field, string value)
        => Validate(ApplySetNodeField(document, nodeId, field, value), $"Set field '{field}' on node '{nodeId}'.");

    /// <summary>The apply step of <see cref="SetNodeField"/>: the edit without graph validation.</summary>
    internal static LoopEditApplication ApplySetNodeField(string document, string nodeId, string field, string value)
    {
        if (string.IsNullOrWhiteSpace(field))
            return LoopEditApplication.Failed(0, FieldRequired);

        if (!TryParseRoot(document, out var root, out var parseError))
            return LoopEditApplication.Failed(0, parseError!);

        var node = FindNode(root, nodeId);
        if (node == null)
            return LoopEditApplication.Failed(0, $"No node with id '{nodeId}' exists in the current loop.");
        if (node["config"] is not JsonObject config)
            return LoopEditApplication.Failed(0, $"Node '{nodeId}' has no config object to edit.");

        if (StructuredFields.Contains(field))
        {
            if (ParseArray(value) is not { } array)
                return LoopEditApplication.Failed(0,
                    $"Field '{field}' holds a JSON array, and value is not one. Pass the whole array as JSON, "
                    + $"e.g. {StructuredFieldExample(field)}. No change made.");
            config[field] = array;
        }
        else
        {
            config[field] = JsonValue.Create(value);
        }
        return LoopEditApplication.Landed(1, root);
    }

    private static JsonArray? ParseArray(string value)
    {
        try
        {
            return JsonText.Parse(value) as JsonArray;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string StructuredFieldExample(string field) => field switch
    {
        "outputs" => "[{\"name\":\"approve\"},{\"name\":\"reject\"}]",
        "matchRules" => "[{\"pattern\":\"(?m)^REJECT$\",\"edgeName\":\"reject\"}]",
        "cases" => "[{\"variant\":\"PrExists\",\"edgeName\":\"has-pr\"}]",
        _ => "[\"read\",\"write\"]",
    };

    /// <summary>
    /// Replace a unique occurrence of <paramref name="oldString"/> in the raw JSON
    /// document text — the escape hatch for structural nudges (edges, ids, node
    /// scaffolding) a field edit can't reach. Zero or multiple matches change
    /// nothing. The result is still re-validated before it is returned. A result that
    /// is still an old-format (v1) document comes back upgraded to v2; a v2 one
    /// changes only in the replaced bytes.
    /// </summary>
    public static LoopEditResult EditFile(string document, string oldString, string newString)
        => Validate(ApplyEditFile(document, oldString, newString), "Edited the raw loop document.");

    /// <summary>
    /// The apply step of <see cref="EditFile"/>: the edit without graph validation,
    /// refused when the edited text does not parse as a loop document.
    /// </summary>
    internal static LoopEditApplication ApplyEditFile(string document, string oldString, string newString)
    {
        if (string.IsNullOrEmpty(oldString))
            return LoopEditApplication.Failed(0, "old_string must not be empty.");

        var count = CountOccurrences(document, oldString);
        if (count == 0)
            return LoopEditApplication.Failed(0, "old_string was not found in the loop document; no change made.");
        if (count > 1)
            return LoopEditApplication.Failed(count,
                $"old_string matches {count} times in the loop document; make it unique (include surrounding context). No change made.");

        var edited = ReplaceOnce(document, oldString, newString);
        return Read(edited).ParseError is { } parseError
            ? LoopEditApplication.Failed(1, InvalidJson(parseError))
            : LoopEditApplication.Landed(1, edited);
    }

    /// <summary>
    /// Apply an Edit List (ADR-0028) to <paramref name="document"/>, in order,
    /// through the same apply steps as the scoped edits, stopping at the first edit
    /// that does not land. After each edit the document is re-rendered through
    /// <see cref="LoopTemplateDocument.Render(JsonNode)"/>, the layout <c>get_loop_template</c> returns, so a later
    /// <c>editFile</c> matches the text the agent read. The graph is never
    /// validated here: only the final document has to be a valid loop, and the
    /// caller checks it.
    /// </summary>
    public static LoopEditListResult ApplyEditList(string document, IReadOnlyList<LoopTemplateEdit?> edits)
    {
        for (var index = 0; index < edits.Count; index++)
        {
            var edit = edits[index];
            var applied = edit is null
                ? LoopEditApplication.Failed(0, "An edit must be an object with an op.")
                : ApplyEdit(document, edit);
            if (applied.Error != null)
                return new(null, new LoopEditListFailure(index, edit?.Op, edit?.NodeId, edit?.Field, applied.Error));
            document = LoopTemplateDocument.Render(applied.Root ?? JsonText.Parse(applied.Text!)!);
        }
        return new(document, null);
    }

    private static LoopEditApplication ApplyEdit(string document, LoopTemplateEdit edit) => edit.Op switch
    {
        EditNodeFieldOp when Missing(edit, ("nodeId", edit.NodeId), ("field", edit.Field), ("oldString", NonEmpty(edit.OldString)), ("newString", edit.NewString)) is { } missing
            => LoopEditApplication.Failed(0, missing),
        EditNodeFieldOp => ApplyEditNodeField(document, edit.NodeId!, edit.Field!, edit.OldString!, edit.NewString!),
        SetNodeFieldOp when Missing(edit, ("nodeId", edit.NodeId), ("field", edit.Field), ("value", edit.Value)) is { } missing
            => LoopEditApplication.Failed(0, missing),
        SetNodeFieldOp => ApplySetNodeField(document, edit.NodeId!, edit.Field!, edit.Value!),
        EditFileOp when Missing(edit, ("oldString", NonEmpty(edit.OldString)), ("newString", edit.NewString)) is { } missing
            => LoopEditApplication.Failed(0, missing),
        EditFileOp => ApplyEditFile(document, edit.OldString!, edit.NewString!),
        _ => LoopEditApplication.Failed(0,
            $"op must be one of {EditNodeFieldOp}, {SetNodeFieldOp} or {EditFileOp}, not {(edit.Op is null ? "missing" : $"'{edit.Op}'")}."),
    };

    private static string? Missing(LoopTemplateEdit edit, params (string Name, string? Value)[] members)
    {
        var missing = members.Where(member => member.Value is null).Select(member => member.Name).ToList();
        return missing.Count == 0 ? null : $"{edit.Op} needs {string.Join(", ", missing)}.";
    }

    /// <summary>An empty oldString counts as missing, so the list names it in its own words rather than the editor tools' old_string.</summary>
    private static string? NonEmpty(string? text) => string.IsNullOrEmpty(text) ? null : text;

    /// <summary>
    /// Validate and accept a whole-document replacement (the <c>update_current_loop</c>
    /// escape hatch, retrofitted with the same synchronous ack). A document that
    /// fails graph validation is rejected up front and the canvas is left untouched.
    /// An old-format (v1) document is upgraded to v2 rather than rejected, so an
    /// agent writing from memory of the old format still lands its edit.
    /// </summary>
    public static LoopEditResult ReplaceDocument(string document)
    {
        var check = Check(document);
        if (check.ParseError != null)
            return LoopEditResult.MatchFailure(0, $"document is not valid JSON: {check.ParseError}.");
        if (check.ValidationErrors.Count > 0)
            return LoopEditResult.Invalid(1, check.ValidationErrors);

        return LoopEditResult.Success(1, check.Document, "Replaced the full loop document.");
    }

    // -- internals -------------------------------------------------------------

    /// <summary>
    /// Validate what an apply step produced and turn the outcome into a
    /// <see cref="LoopEditResult"/>. Shared tail of the scoped edits, so
    /// reject-on-invalid behaves identically for all of them.
    /// </summary>
    private static LoopEditResult Validate(LoopEditApplication applied, string summary)
    {
        if (applied.Error != null)
            return LoopEditResult.MatchFailure(applied.MatchCount, applied.Error);

        var check = Check(applied.Text ?? applied.Root!.ToJsonString(OutputOptions));
        // An apply step only lands a document that parses, so a parse error here would
        // be a bug rather than bad input; surface it as a match failure rather than throw.
        if (check.ParseError != null)
            return LoopEditResult.MatchFailure(applied.MatchCount, InvalidJson(check.ParseError));
        if (check.ValidationErrors.Count > 0)
            return LoopEditResult.Invalid(applied.MatchCount, check.ValidationErrors);

        return LoopEditResult.Success(applied.MatchCount, check.Document, summary);
    }

    private static string InvalidJson(string parseError) => $"The edit produced invalid JSON: {parseError}. No change made.";

    private static bool TryResolveField(
        string document, string nodeId, string field,
        out JsonObject? root, out JsonObject? config, out JsonNode? current, out string? error)
    {
        root = null; config = null; current = null; error = null;

        if (string.IsNullOrWhiteSpace(field))
        {
            error = FieldRequired;
            return false;
        }
        if (!TryParseRoot(document, out var parsed, out var parseError))
        {
            error = parseError;
            return false;
        }

        var node = FindNode(parsed, nodeId);
        if (node == null)
        {
            error = $"No node with id '{nodeId}' exists in the current loop.";
            return false;
        }
        if (node["config"] is not JsonObject cfg)
        {
            error = $"Node '{nodeId}' has no config object to edit.";
            return false;
        }
        if (!cfg.TryGetPropertyValue(field, out var value))
        {
            error = $"Field '{field}' does not exist on node '{nodeId}'.";
            return false;
        }

        root = parsed;
        config = cfg;
        current = value;
        return true;
    }

    private static JsonObject? FindNode(JsonObject root, string nodeId)
    {
        if (root["nodes"] is not JsonArray nodes) return null;
        foreach (var candidate in nodes)
        {
            if (candidate is JsonObject node && (string?)node["id"] == nodeId)
                return node;
        }
        return null;
    }

    private static bool TryParseRoot(string document, out JsonObject root, out string? error)
    {
        root = null!;
        try
        {
            if (JsonText.Parse(document) is JsonObject obj)
            {
                root = obj;
                error = null;
                return true;
            }
            error = "The loop document is not a JSON object.";
            return false;
        }
        catch (JsonException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// The checks every loop document goes through, a loop edit's and a
    /// proposal's alike: upgraded to v2 (an old-format document; any other is
    /// left as it is), its <c>nodes</c>/<c>edges</c> read into the graph DTO, and
    /// that graph run through <see cref="LoopTemplateValidator"/>.
    /// <paramref name="prepare"/> runs on the graph before it is validated, and a
    /// refusal it returns ends the check there. A
    /// parse failure comes back as <see cref="LoopDocumentCheck.ParseError"/>,
    /// apart from graph-validation errors, so callers can tell "not JSON" from
    /// "graph is wrong".
    /// </summary>
    internal static LoopDocumentCheck Check(string document, Func<LoopTemplateGraph, string?>? prepare = null)
    {
        var (upgraded, graph, parseError) = Read(document);
        if (graph == null)
            return new(upgraded, null, parseError, null, []);

        return prepare?.Invoke(graph) is { } refusal
            ? new(upgraded, graph, null, refusal, [])
            : new(upgraded, graph, null, null, LoopTemplateValidator.Validate(graph));
    }

    /// <summary>A loop document upgraded to v2 and read into its graph, or why it could not be read.</summary>
    private static (string Document, LoopTemplateGraph? Graph, string? ParseError) Read(string document)
    {
        document = LoopDocumentUpgrader.Upgrade(document);
        LoopDocumentShape? shape;
        try
        {
            shape = JsonText.Parse(document).Deserialize<LoopDocumentShape>(GraphParseOptions);
        }
        catch (JsonException ex)
        {
            return (document, null, ex.Message);
        }

        if (shape == null)
            return (document, null, "The loop document is empty.");

        return (document, new LoopTemplateGraph(
            Guid.Empty,
            shape.Nodes ?? new List<LoopNodeDto>(),
            shape.Edges ?? new List<LoopNodeEdgeDto>()), null);
    }

    /// <summary><see cref="Check(string, Func{LoopTemplateGraph, string?}?)"/> over a parsed document, as compact JSON.</summary>
    internal static LoopDocumentCheck Check(JsonObject root, Func<LoopTemplateGraph, string?>? prepare = null)
        => Check(root.ToJsonString(GraphParseOptions), prepare);

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }

    private static string ReplaceOnce(string haystack, string needle, string replacement)
    {
        var index = haystack.IndexOf(needle, StringComparison.Ordinal);
        return index < 0
            ? haystack
            : haystack[..index] + replacement + haystack[(index + needle.Length)..];
    }

    /// <summary>The subset of an <c>ild-loop-template/v2</c> document the validator needs.</summary>
    private sealed class LoopDocumentShape
    {
        public List<LoopNodeDto>? Nodes { get; set; }
        public List<LoopNodeEdgeDto>? Edges { get; set; }
    }
}
