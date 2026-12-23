using ILD.Core.Services.Implementations.CliConfigure;
using ILD.Data.DTOs;
using ILD.Data.Entities;

namespace ILD.Core.Services.Interfaces;

public interface IAgentAdapter
{
    string Name { get; }
    string[] SupportedProviderTypes { get; }
    ConfigFieldDescriptor[] ConfigSchema { get; }
    AdapterModelSupport ModelSupport { get; }

    /// <summary>What this adapter declares about its provider type; see <see cref="AgentAdapterTraits"/>.</summary>
    AgentAdapterTraits Traits { get; }

    /// <summary>
    /// How a run of <paramref name="provider"/> gets its model credential, or null when this adapter does not say.
    /// </summary>
    CredentialPath? CredentialPathFor(AiProvider provider) => null;

    /// <summary>Why <paramref name="provider"/> cannot launch for want of a sign-in, or null when it can.</summary>
    Task<string?> NotSignedInMessageAsync(AiProvider provider, CancellationToken ct) => Task.FromResult<string?>(null);

    /// <summary>Adds what this CLI needs to be opened to change its settings (ADR-0056), beyond the settings files.</summary>
    void PrepareSettingsTerminal(SettingsTerminal terminal) => throw new InvalidOperationException($"{Name} has no CLI ILD can configure.");

    Task<NodeExecutionResult> ExecuteAsync(AgentExecutionContext context);

    /// <summary>
    /// Whether the run has a session <paramref name="sessionId"/> of this CLI that an agent terminal can continue.
    /// <paramref name="provider"/> is the one whose CLI is asked, where asking it is what it takes.
    /// </summary>
    Task<bool> HasSessionAsync(AiProvider provider, Guid runId, string worktreePath, string sessionId, CancellationToken ct) => Task.FromResult(false);

    /// <summary>
    /// Makes the CLI ready to be opened in a terminal of the run, on session <see cref="AgentExecutionContext.SessionId"/>:
    /// continuing it when <see cref="AgentExecutionContext.IncomingSessionId"/> is set, else starting it. Throws
    /// <see cref="AgentTerminalRefusedException"/> when it cannot be opened.
    /// </summary>
    Task<InteractiveAgent> OpenInteractiveAsync(AgentExecutionContext context)
        => throw new AgentTerminalRefusedException("ILD can't open this CLI in a terminal.");
}
