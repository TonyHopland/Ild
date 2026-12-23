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

    Task<NodeExecutionResult> ExecuteAsync(AgentExecutionContext context);

    /// <summary>Why this adapter's CLI cannot be opened in an agent terminal; null when it can.</summary>
    string? InteractiveUnavailableReason => "ILD can't open this CLI in a terminal yet.";

    /// <summary>Whether the run has a session <paramref name="sessionId"/> of this CLI that an agent terminal can continue.</summary>
    Task<bool> HasSessionAsync(Guid runId, string worktreePath, string sessionId, CancellationToken ct) => Task.FromResult(false);

    /// <summary>
    /// Makes the CLI ready to be opened in a terminal of the run, on session <see cref="AgentExecutionContext.SessionId"/>:
    /// continuing it when <see cref="AgentExecutionContext.IncomingSessionId"/> is set, else starting it. Throws
    /// <see cref="AgentTerminalRefusedException"/> when it cannot be opened.
    /// </summary>
    Task<InteractiveAgent> OpenInteractiveAsync(AgentExecutionContext context)
        => throw new AgentTerminalRefusedException(InteractiveUnavailableReason ?? "ILD can't open this CLI in a terminal yet.");
}
