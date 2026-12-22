using System.Text;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations.Adapters;

/// <summary>Result of splitting an "Extra CLI arguments" value: the tokens, or what is wrong with it and no tokens.</summary>
public sealed record ExtraCliArgsTokens(IReadOnlyList<string> Tokens, string? Error);

/// <summary>
/// The per-provider "Extra CLI arguments" value (<see cref="AiProviderConfig.ExtraArgs"/>).
/// It is split like a shell command line but never handed to a shell: the tokens go
/// straight into the agent's argv, so nothing is expanded, globbed or substituted.
/// </summary>
public static class ExtraCliArgs
{
    /// <summary>
    /// Split <paramref name="raw"/> into argv tokens. Whitespace separates tokens;
    /// <c>'…'</c> is taken literally; <c>"…"</c> groups words; a backslash outside
    /// single quotes makes the next character literal. Quoted parts join the text
    /// next to them, and <c>""</c> is an empty token. An unbalanced quote or a
    /// trailing lone backslash is an error.
    /// </summary>
    public static ExtraCliArgsTokens Tokenize(string? raw)
    {
        var (commands, error) = Parse(raw, operators: false);
        return new(error is null && commands.Count > 0 ? commands[0] : [], error);
    }

    /// <summary>
    /// Split a command line into its simple commands, each as its tokens as <see cref="Tokenize"/> reads them, ending a command at
    /// an unquoted <c>;</c>, <c>&amp;</c>, <c>|</c>, parenthesis or newline. For matching what an agent typed against a check;
    /// what the line is made of is never run. A line that cannot be read has no commands.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<string>> Commands(string? line)
        => Parse(line, operators: true) is ({ } commands, null) ? commands : [];

    private static (List<List<string>> Commands, string? Error) Parse(string? raw, bool operators)
    {
        var commands = new List<List<string>>();
        if (string.IsNullOrWhiteSpace(raw)) return (commands, null);

        var tokens = new List<string>();
        var current = new StringBuilder();
        var inToken = false;
        char? quote = null;

        void EndToken()
        {
            if (inToken) tokens.Add(current.ToString());
            current.Clear();
            inToken = false;
        }

        void EndCommand()
        {
            EndToken();
            if (tokens.Count == 0) return;
            commands.Add(tokens);
            tokens = [];
        }

        for (var i = 0; i < raw.Length; i++)
        {
            var c = raw[i];
            if (quote == '\'')
            {
                if (c == '\'') quote = null;
                else current.Append(c);
                continue;
            }

            if (c == '\\')
            {
                if (i + 1 == raw.Length)
                    return Failed("the backslash at the end has nothing to escape.");
                current.Append(raw[++i]);
                inToken = true;
                continue;
            }

            if (quote == '"')
            {
                if (c == '"') quote = null;
                else current.Append(c);
                continue;
            }

            if (c is '\'' or '"')
            {
                quote = c;
                inToken = true;
            }
            else if (operators && c is ';' or '&' or '|' or '(' or ')' or '\n')
                EndCommand();
            else if (c is ' ' or '\t' or '\r' or '\n')
                EndToken();
            else
            {
                current.Append(c);
                inToken = true;
            }
        }

        if (quote is { } open)
            return Failed($"the {open} quote is not closed.");
        EndCommand();
        return (commands, null);

        static (List<List<string>>, string?) Failed(string error) => ([], error);
    }

    /// <summary>
    /// Show <paramref name="tokens"/> as one line that <see cref="Tokenize"/> splits
    /// back into the same tokens: plain tokens as they are, anything else in double
    /// quotes with <c>"</c> and <c>\</c> escaped.
    /// </summary>
    public static string Format(IEnumerable<string> tokens)
        => string.Join(' ', tokens.Select(token =>
            token.Length > 0 && !token.Any(c => char.IsWhiteSpace(c) || c is '\'' or '"' or '\\')
                ? token
                : "\"" + token.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""));

    /// <summary>
    /// The save-time check for a provider whose type declares <paramref name="rules"/>:
    /// the value must split, and may not contain a bare <c>--</c> (it would move the
    /// prompt), the model flag (the Model field owns it), a flag ILD already sets
    /// for that adapter or would be undone by, or a config override of a key ILD
    /// sets. Returns the message to show, or null when the value is fine.
    /// </summary>
    public static string? Validate(ExtraCliArgsRules rules, string? raw)
    {
        var (tokens, error) = Tokenize(raw);
        if (error is not null) return "Extra CLI arguments: " + error;

        var attached = rules.AttachedShortValues;
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token == "--")
                return "Extra CLI arguments: a bare -- is not allowed, because it would move the prompt.";
            if (rules.RefusedConfigKeys is { } refusedConfigKeys && ConfigOverride(tokens, ref i) is var (configFlag, value))
            {
                if (value is null)
                    return $"Extra CLI arguments: {configFlag} is not allowed without a key=value after it.";
                var key = value.Split('=')[0].Trim();
                if (refusedConfigKeys.TryGetValue(key.Split('.')[0], out var setByIld))
                    return $"Extra CLI arguments: {configFlag} {key} is not allowed, because ILD sets {setByIld} itself.";
                continue;
            }
            if (IsFlag(token, "--model", attached) || (rules.ModelHasShortFlag && IsFlag(token, "-m", attached)))
                return "Extra CLI arguments: --model is not allowed here. Set the model with the Model field instead.";
            if (rules.ReservedFlags.FirstOrDefault(flag => IsFlag(token, flag, attached)) is { } owned)
                return $"Extra CLI arguments: {owned} is not allowed, because {rules.ReservedFlagReasons?.GetValueOrDefault(owned) ?? "ILD already sets it for this provider"}.";
        }
        return null;
    }

    /// <summary>
    /// <paramref name="own"/> laid over <paramref name="defaults"/> flag by flag: a flag with
    /// the values after it is one unit, a flag <paramref name="own"/> sets replaces every use of
    /// it in <paramref name="defaults"/>, and the other defaults stay, ahead of the own ones.
    /// <c>--flag value</c> and <c>--flag=value</c> are the same flag, as are the spellings
    /// paired in <see cref="ExtraCliArgsRules.LongForms"/>, and config overrides count
    /// per key where the CLI takes them. A value that does not split counts as empty.
    /// </summary>
    public static string Merge(ExtraCliArgsRules rules, string? defaults, string? own)
    {
        var ownUnits = Units(rules, Tokenize(own).Tokens);
        var replaced = ownUnits.Select(u => u.Flag).Where(f => f is not null).ToHashSet(StringComparer.Ordinal);
        return Format(Units(rules, Tokenize(defaults).Tokens)
            .Where(u => u.Flag is null || !replaced.Contains(u.Flag))
            .Concat(ownUnits)
            .SelectMany(u => u.Tokens));
    }

    /// <summary>
    /// The own value that, merged over <paramref name="defaults"/>, gives <paramref name="effective"/>: the
    /// flags used differently there, each with every use of it, and those the defaults would put ahead of one they
    /// were behind and can cancel. A flag only the defaults have cannot be left out.
    /// </summary>
    public static string? Rebase(ExtraCliArgsRules rules, string? effective, string? defaults)
    {
        var wanted = Units(rules, Tokenize(effective).Tokens);
        var inherited = Units(rules, Tokenize(defaults).Tokens);
        var wantedByFlag = ByFlag(rules, effective);
        var inheritedByFlag = ByFlag(rules, defaults);
        var own = wantedByFlag
            .Where(f => !inheritedByFlag.TryGetValue(f.Key, out var same) || !SameUses(rules, same, f.Value))
            .Select(f => f.Key)
            .ToHashSet(StringComparer.Ordinal);

        // A default ahead of one it was launched behind, and can cancel, has to follow with the own values.
        int Default(string key) => inherited.FindIndex(u => Key(u) == key);
        while (wanted.Select(Key).Where((key, i) => !own.Contains(key) && wanted.Take(i).Select(Key)
                   .Any(earlier => CanCancel(earlier, key) && (own.Contains(earlier) || Default(earlier) > Default(key))))
               .FirstOrDefault() is { } late)
            own.Add(late);

        var tokens = wanted.Where(u => own.Contains(Key(u))).SelectMany(u => u.Tokens).ToList();
        return tokens.Count == 0 ? null : Format(tokens);
    }

    /// <summary>A line for each flag that <paramref name="after"/> uses differently from <paramref name="before"/>.</summary>
    public static IEnumerable<string> Changes(ExtraCliArgsRules rules, string? before, string? after)
    {
        var old = ByFlag(rules, before);
        var now = ByFlag(rules, after);
        foreach (var flag in old.Keys.Union(now.Keys))
        {
            if (!now.TryGetValue(flag, out var uses)) yield return $"CLI argument removed: {Shown(old[flag])}";
            else if (!old.TryGetValue(flag, out var were)) yield return $"CLI argument added: {Shown(uses)}";
            else if (!SameUses(rules, were, uses)) yield return $"CLI argument changes: {Shown(were)} → {Shown(uses)}";
        }

        static string Shown(List<(string? Flag, List<string> Tokens)> uses) => Format(uses.SelectMany(u => u.Tokens));
    }

    private static Dictionary<string, List<(string? Flag, List<string> Tokens)>> ByFlag(ExtraCliArgsRules rules, string? raw)
        => Units(rules, Tokenize(raw).Tokens).GroupBy(Key).ToDictionary(g => g.Key, g => g.ToList());

    // Pairs where the later one wins: --x and --no-x, codex's --enable and --disable, and a config key and one inside it.
    private static bool CanCancel(string a, string b)
    {
        return Negates(a, b) || Negates(b, a)
            || (a, b) is ("--enable", "--disable") or ("--disable", "--enable")
            || (a.StartsWith("--config ", StringComparison.Ordinal) && b.StartsWith("--config ", StringComparison.Ordinal)
                && (a.StartsWith(b + ".", StringComparison.Ordinal) || b.StartsWith(a + ".", StringComparison.Ordinal)));

        static bool Negates(string no, string flag)
            => no.StartsWith("--no-", StringComparison.Ordinal) && flag == "--" + no["--no-".Length..];
    }

    // Arguments before the first flag belong to none.
    private static string Key((string? Flag, List<string> Tokens) unit) => unit.Flag ?? string.Empty;

    private static bool SameUses(
        ExtraCliArgsRules rules, List<(string? Flag, List<string> Tokens)> a, List<(string? Flag, List<string> Tokens)> b)
        => a.Count == b.Count && a.Zip(b).All(pair => Values(rules, pair.First).SequenceEqual(Values(rules, pair.Second)));

    // What a use of a flag gives it, however it is spelled.
    private static IEnumerable<string> Values(ExtraCliArgsRules rules, (string? Flag, List<string> Tokens) unit)
    {
        var tokens = unit.Tokens;
        if (unit.Flag is null) return tokens;
        var i = 0;
        if (rules.RefusedConfigKeys is not null && ConfigOverride(tokens, ref i) is var (_, value))
            return tokens.Skip(i + 1).Prepend(value ?? string.Empty);
        var first = tokens[0];
        if (rules.AttachedShortValues && first[1] != '-' && first.Length > 2)
            return tokens.Skip(1).Prepend(first[2] == '=' ? first[3..] : first[2..]);
        var equals = first.IndexOf('=');
        return equals < 0 ? tokens.Skip(1) : tokens.Skip(1).Prepend(first[(equals + 1)..]);
    }

    private static List<(string? Flag, List<string> Tokens)> Units(ExtraCliArgsRules rules, IReadOnlyList<string> tokens)
    {
        var units = new List<(string? Flag, List<string> Tokens)>();
        for (var i = 0; i < tokens.Count; i++)
        {
            var start = i;
            var token = tokens[i];
            string? flag = null;
            if (rules.RefusedConfigKeys is not null && ConfigOverride(tokens, ref i) is var (_, value))
                flag = "--config " + value?.Split('=')[0].Trim();
            else if (IsFlagToken(token))
            {
                flag = rules.AttachedShortValues && token[1] != '-' && token.Length > 2 ? token[..2] : token.Split('=')[0];
                flag = rules.LongForms?.GetValueOrDefault(flag) ?? flag;
            }

            var taken = tokens.Skip(start).Take(i - start + 1);
            if (flag is null && units.Count > 0)
                units[^1].Tokens.AddRange(taken);
            else
                units.Add((flag, taken.ToList()));
        }
        return units;
    }

    // Not a negative number, nor a value that only opens with a dash ("- be brief").
    private static bool IsFlagToken(string token)
        => token.Length > 1 && token[0] == '-' && !char.IsAsciiDigit(token[1]) && !token.Split('=')[0].Any(char.IsWhiteSpace);

    // The flag and value of a codex config override at tokens[i], in each form codex
    // takes: "-c v" and "--config v" (i moves past v), "--config=v", "-cv" and "-c=v".
    // The value is null when nothing follows, or a flag does, which codex will not
    // take as a value either. Null when tokens[i] is not an override.
    private static (string Flag, string? Value)? ConfigOverride(IReadOnlyList<string> tokens, ref int i)
    {
        var token = tokens[i];
        if (token is "-c" or "--config")
            return (token, i + 1 < tokens.Count && !tokens[i + 1].StartsWith('-') ? tokens[++i] : null);
        if (token.StartsWith("--config=", StringComparison.Ordinal))
            return ("--config", token["--config=".Length..]);
        if (token.StartsWith("-c", StringComparison.Ordinal) && token.Length > 2)
            return ("-c", token[2] == '=' ? token[3..] : token[2..]);
        return null;
    }

    /// <summary>
    /// The tokens to launch <paramref name="provider"/>'s agent with. A stored value
    /// that does not split (saved around <see cref="Validate"/>, e.g. by an older
    /// build) is logged and dropped, so the run goes ahead without it.
    /// </summary>
    public static IReadOnlyList<string> ForLaunch(AiProvider provider, ILogger logger)
    {
        var (tokens, error) = Tokenize(AiProviderConfig.Parse(provider.Config).ExtraArgs);
        if (error is null) return tokens;

        logger.LogWarning(
            "Launching AI provider {ProviderName} ({ProviderId}) without its extra CLI arguments: {Error}",
            provider.Name, provider.Id, error);
        return tokens;
    }

    private static bool IsFlag(string token, string flag, bool attachedShortValues)
        => token == flag
           || token.StartsWith(flag + "=", StringComparison.Ordinal)
           || (attachedShortValues && flag.Length == 2 && flag[0] == '-' && flag[1] != '-'
               && token.StartsWith(flag, StringComparison.Ordinal));
}
