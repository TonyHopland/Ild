using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Implementations.CliConfigure;
using ILD.Core.Services.RunHosts;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Core.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Core.Services.Implementations;

public class AgentAdapterRegistry : IAgentAdapterRegistry
{
    private readonly IServiceProvider _sp;
    // Case-insensitive like the providers API and the tool catalog, so a provider
    // saved as "COPILOT" still reaches the Copilot adapter.
    private readonly Dictionary<string, Type> _adapterTypes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AdapterModelSupport> _modelSupport = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AgentAdapterTraits> _traits = new(StringComparer.OrdinalIgnoreCase);

    public AgentAdapterRegistry(IServiceProvider sp, IEnumerable<IAgentAdapter> adapters)
    {
        _sp = sp;
        foreach (var adapter in adapters)
        {
            var adapterType = adapter.GetType();
            foreach (var type in adapter.SupportedProviderTypes)
            {
                _adapterTypes[type] = adapterType;
                _modelSupport[type] = adapter.ModelSupport;
                _traits[type] = adapter.Traits;
            }
        }
    }

    public Func<IAgentAdapter> ResolveForProvider(AiProvider provider)
    {
        if (!_adapterTypes.TryGetValue(provider.Type, out var adapterType))
            throw new InvalidOperationException(
                $"No adapter registered for provider type '{provider.Type}'");

        return () =>
        {
            var adapter = (IAgentAdapter)ActivatorUtilities.CreateInstance(_sp, adapterType);
            return _sp.GetService<IManagedAgentUsage>() is { } usage
                ? new LeasingAdapter(adapter, usage, provider.Type, _sp.GetService<IRunCommands>())
                : adapter;
        };
    }

    /// <summary>Holds the managed agent's in-use lease for exactly the duration of each execution.</summary>
    private sealed class LeasingAdapter(IAgentAdapter inner, IManagedAgentUsage usage, string providerType, IRunCommands? runs) : IAgentAdapter
    {
        public string Name => inner.Name;
        public string[] SupportedProviderTypes => inner.SupportedProviderTypes;
        public ConfigFieldDescriptor[] ConfigSchema => inner.ConfigSchema;
        public AdapterModelSupport ModelSupport => inner.ModelSupport;
        public AgentAdapterTraits Traits => inner.Traits;
        public CredentialPath? CredentialPathFor(AiProvider provider) => inner.CredentialPathFor(provider);
        public Task<string?> NotSignedInMessageAsync(AiProvider provider, CancellationToken ct) => inner.NotSignedInMessageAsync(provider, ct);
        public void PrepareSettingsTerminal(SettingsTerminal terminal) => inner.PrepareSettingsTerminal(terminal);

        public async Task<NodeExecutionResult> ExecuteAsync(AgentExecutionContext context)
        {
            try { await PrepareAgentAsync(context); }
            catch (AgentUnavailableException ex) { return NodeExecutionResult.Fail(ex.Message, failure: FailureKind.Failed); }
            using var lease = usage.Acquire(providerType);
            return await inner.ExecuteAsync(context);
        }

        public Task<bool> HasSessionAsync(AiProvider provider, Guid runId, string worktreePath, string sessionId, CancellationToken ct)
            => inner.HasSessionAsync(provider, runId, worktreePath, sessionId, ct);

        public async Task<InteractiveAgent> OpenInteractiveAsync(AgentExecutionContext context)
        {
            try { await PrepareAgentAsync(context); }
            catch (AgentUnavailableException ex) { throw new AgentTerminalRefusedException(ex.Message); }
            // Held for as long as the terminal is open, as the CLI in it runs from the install.
            var lease = usage.Acquire(providerType);
            try
            {
                var agent = await inner.OpenInteractiveAsync(context);
                return new InteractiveAgent(agent.Command, agent.NotStartedHelp, agent.SaveSessionsAsync, async () =>
                {
                    try { await agent.DisposeAsync(); }
                    finally { lease?.Dispose(); }
                });
            }
            catch
            {
                lease?.Dispose();
                throw;
            }
        }

        // A provider with a binary of its own does not launch ILD's agent. One whose path ends in the agent's name does: a run or
        // chat in a container launches a rooted path by its file name, from its own PATH.
        private Task PrepareAgentAsync(AgentExecutionContext context)
        {
            if (runs is null || ManagedAgentCatalog.Find(providerType) is not { } agent)
                return Task.CompletedTask;
            var binary = AiProviderConfig.Parse(context.Provider.Config).BinaryPath;
            if (binary is not null && binary != agent.BinaryName && !(Path.IsPathRooted(binary) && Path.GetFileName(binary) == agent.BinaryName))
                return Task.CompletedTask;
            var progress = context.ProgressCallback;
            return runs.PrepareAgentAsync(context.RunContext.WorktreePath, agent,
                progress is null ? null : () => progress($"Waiting for {agent.DisplayName} to be installed…\n"), context.Cancel);
        }
    }

    public CredentialPath? GetCredentialPath(AiProvider provider)
        => _adapterTypes.ContainsKey(provider.Type) ? ResolveForProvider(provider)().CredentialPathFor(provider) : null;

    public string[] GetAllSupportedProviderTypes()
    {
        return _adapterTypes.Keys.ToArray();
    }

    public AdapterModelSupport GetModelSupport(string providerType)
    {
        return string.IsNullOrWhiteSpace(providerType)
            ? AdapterModelSupport.Unsupported
            : _modelSupport.GetValueOrDefault(providerType, AdapterModelSupport.Unsupported);
    }

    public AgentAdapterTraits GetTraits(string? providerType)
    {
        return string.IsNullOrWhiteSpace(providerType)
            ? AgentAdapterTraits.None
            : _traits.GetValueOrDefault(providerType.Trim(), AgentAdapterTraits.None);
    }
}
