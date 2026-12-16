using System.Globalization;
using System.Text;

namespace ILD.Data.DTOs;

/// <summary>A loop variable a prompt template uses and the size of its value in UTF-8 bytes.</summary>
public sealed record PromptVariableSize(string Name, int Bytes);

/// <summary>
/// The most one command-line argument can carry: Linux refuses one over 128 KB (131072 bytes, counted in bytes rather than
/// characters, the terminating NUL included).
/// </summary>
public static class AgentPromptLimit
{
    public const int MaxArgumentBytes = 131071;

    private const int NamedVariables = 5;

    /// <summary>The message for a prompt too large to pass as an argument, or null when it fits.</summary>
    public static string? TooLargeMessage(string cliName, string prompt, IReadOnlyList<PromptVariableSize>? variables)
    {
        var bytes = Encoding.UTF8.GetByteCount(prompt);
        if (bytes <= MaxArgumentBytes) return null;

        var message = $"[{cliName}-error] the prompt is {Format(bytes)} bytes and {cliName} takes it as one command-line argument, which can hold at most {Format(MaxArgumentBytes)} bytes. The agent was not started.";
        var largest = (variables ?? []).OrderByDescending(v => v.Bytes).Take(NamedVariables).Where(v => v.Bytes > 0).ToList();
        return largest.Count == 0
            ? message
            : $"{message} Largest loop variables used in it: {string.Join(", ", largest.Select(v => $"{v.Name} ({Format(v.Bytes)} bytes)"))}. Shorten them and run the step again.";
    }

    private static string Format(int n) => n.ToString("N0", CultureInfo.InvariantCulture);
}
