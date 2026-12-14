using ILD.Data.Entities;

namespace ILD.Data;

public enum LoopTemplateVersionSaveOutcome
{
    Saved,
    TemplateNotFound,

    /// <summary>Another version was saved first; nothing was written.</summary>
    Conflict,
}

/// <summary>A save of a loop template's next version, and what it did to the template's requests (ADR-0048).</summary>
/// <param name="VersionNumber">The version created; null unless saved.</param>
/// <param name="Approved">The request the save came from, approved by it; null when none was named or it could no longer be.</param>
/// <param name="Staled">The template's other pending requests the save made stale, to announce.</param>
public sealed record LoopTemplateVersionSave(
    LoopTemplateVersionSaveOutcome Outcome,
    int? VersionNumber,
    Request? Approved,
    IReadOnlyList<Request> Staled);

/// <summary>What approving a loop template request through a save came to, kept as the request's outcome.</summary>
public static class LoopTemplateOutcome
{
    private const string Prefix = "version ";
    private const string Edited = ", edited in the Loop Editor";
    private const string Direct = ", changed directly (Allow)";

    public static string Format(int version, bool editedBeforeSave) => $"{Prefix}{version}{(editedBeforeSave ? Edited : string.Empty)}";

    /// <summary>The outcome of a change made without asking, under Allow: nobody approved it.</summary>
    public static string FormatDirect(int version) => $"{Prefix}{version}{Direct}";

    /// <summary>The version a request was saved as and whether it was edited first; nulls for an outcome that is none of these.</summary>
    public static (int? Version, bool EditedBeforeSave) Parse(string? outcome)
    {
        if (outcome is null || !outcome.StartsWith(Prefix, StringComparison.Ordinal)) return (null, false);
        if (outcome.EndsWith(Direct, StringComparison.Ordinal)) outcome = outcome[..^Direct.Length];
        var edited = outcome.EndsWith(Edited, StringComparison.Ordinal);
        var number = outcome[Prefix.Length..(edited ? outcome.Length - Edited.Length : outcome.Length)];
        return (int.TryParse(number, out var version) ? version : null, edited);
    }
}
