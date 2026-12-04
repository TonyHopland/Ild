using System.Reflection;
using ILD.McpServer;
using ModelContextProtocol.Server;

namespace ILD.Tests;

/// <summary>
/// The tools an ILD chat is served over stdio carry the repository tools for any chat: whether a chat may
/// clone is decided by the agent API per call, never by which tools the server lists.
/// </summary>
public class ChatMcpToolsTests
{
    private static IEnumerable<string?> ServedToolNames() => ExternalAgentTools.RunAndChatToolTypes
        .SelectMany(t => t.GetMethods())
        .Select(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name);

    [Fact]
    public void Chats_are_served_list_repositories_and_clone_repository()
    {
        var names = ServedToolNames().ToList();

        Assert.Contains("list_repositories", names);
        Assert.Contains("clone_repository", names);
    }
}
