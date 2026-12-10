using System.Text;

namespace ILD.Core.Services.Implementations.Checks;

/// <summary>
/// Reads shell command text into words, as far as matching a command against a check needs: single and double quotes group,
/// a backslash escapes, and nothing is expanded.
/// </summary>
internal static class ShellWords
{
    /// <summary>The words of <paramref name="text"/> as one command: <c>;</c>, <c>&amp;</c> and <c>|</c> are ordinary characters.</summary>
    public static List<string> Split(string text) => Parse(text, operators: false).FirstOrDefault() ?? [];

    /// <summary>The simple commands of a command line, each as its words, split at an unquoted <c>;</c>, <c>&amp;</c>, <c>|</c>, parenthesis or newline.</summary>
    public static List<List<string>> Commands(string line) => Parse(line, operators: true);

    private static List<List<string>> Parse(string text, bool operators)
    {
        var commands = new List<List<string>>();
        var words = new List<string>();
        var word = new StringBuilder();
        var inWord = false;

        void EndWord()
        {
            if (!inWord) return;
            words.Add(word.ToString());
            word.Clear();
            inWord = false;
        }

        void EndCommand()
        {
            EndWord();
            if (words.Count == 0) return;
            commands.Add(words);
            words = [];
        }

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\'')
            {
                inWord = true;
                for (i++; i < text.Length && text[i] != '\''; i++)
                    word.Append(text[i]);
            }
            else if (c == '"')
            {
                inWord = true;
                for (i++; i < text.Length && text[i] != '"'; i++)
                {
                    if (text[i] == '\\' && i + 1 < text.Length && text[i + 1] is '"' or '\\' or '$' or '`')
                        i++;
                    word.Append(text[i]);
                }
            }
            else if (c == '\\' && i + 1 < text.Length)
            {
                inWord = true;
                word.Append(text[++i]);
            }
            else if (operators && c is ';' or '&' or '|' or '(' or ')' or '\n')
                EndCommand();
            else if (char.IsWhiteSpace(c))
                EndWord();
            else
            {
                inWord = true;
                word.Append(c);
            }
        }
        EndCommand();
        return commands;
    }
}
