namespace ILD.Core.Services.RunHosts;

/// <summary>
/// The environment variable an agent terminal's CLI is started with and everything it starts inherits, so ending the terminal
/// finds them all, those in sessions of their own and those whose parent has gone included.
/// </summary>
public static class AgentTerminalMark
{
    public const string Variable = "ILD_AGENT_TERMINAL";
}
