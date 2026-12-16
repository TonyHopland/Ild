using ILD.Core.Services.Implementations;

namespace ILD.Tests.Fakes;

/// <summary>The permissions block an AI node's prompt opens with, taken off so a test can read the prompt the node itself wrote.</summary>
internal static class RunPromptBlock
{
    public static string Strip(string prompt)
    {
        var block = PermissionsPrompt.ForRun(null) + "\n\n";
        Assert.StartsWith(block, prompt);
        return prompt[block.Length..];
    }
}
