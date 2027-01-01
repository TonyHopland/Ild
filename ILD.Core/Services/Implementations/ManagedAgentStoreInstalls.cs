using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.RunHosts.Tools;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

public sealed partial class ManagedAgentService
{
    /// <summary>
    /// Where runs are in containers or pods: the toolchain store's installer installs and starts the agents, and ILD only records
    /// the versions. It runs no process of its own.
    /// </summary>
    private sealed class StoreInstalls(ManagedAgentService owner, IAgentStoreHost store) : IInstalls
    {
        public bool Offered => store.AgentsFromStore;

        private ManagedAgentVersions Read(ManagedAgent agent) => ManagedAgentVersions.Read(owner._dataRoot, agent);

        private void Change(ManagedAgent agent, Func<ManagedAgentVersions, ManagedAgentVersions> change)
            => ManagedAgentVersions.Change(owner._dataRoot, agent, change);

        public Task<string?> SelectedAsync(ManagedAgent agent, CancellationToken ct)
        {
            var version = Read(agent).Selected;
            // Below the oldest launchable version counts as not installed, so it gets replaced.
            return Task.FromResult(version is not null && agent.MinimumVersion is { } minimum && IsNewer(minimum, version) ? null : version);
        }

        public string? Previous(ManagedAgent agent) => Read(agent).Previous;

        public string? Held(ManagedAgent agent) => Read(agent).Held;

        public void LiftHold(ManagedAgent agent) => Change(agent, record => record with { Held = null });

        public async Task InstallAsync(ManagedAgent agent, string version, CancellationToken ct)
        {
            var wanted = version;
            if (version == "latest")
            {
                var (latest, error) = await owner.GetLatestVersionAsync(agent, ct);
                wanted = latest ?? throw new InvalidOperationException(error);
            }
            if (!ManagedAgentVersions.IsVersion(wanted))
                throw new InvalidOperationException($"'{wanted}' is not a version of {agent.DisplayName}.");

            var manifestUrl = agent.Release is { } release ? owner.ManifestUrlOf(release) : null;
            var installed = await InStoreAsync(new RunAgent(agent, wanted, manifestUrl), exact: false, ct);
            Change(agent, record => record with
            {
                Selected = installed,
                Previous = record.Selected == installed ? null : record.Selected,
                ManifestUrl = manifestUrl,
            });
        }

        // The store may have pruned the version since, so it is installed again before the switch.
        public async Task RollbackAsync(ManagedAgent agent, CancellationToken ct)
        {
            var record = Read(agent);
            await InStoreAsync(new RunAgent(agent, record.Previous!, record.ManifestUrl), exact: true, ct);
            Change(agent, now => now with { Selected = record.Previous, Previous = null, Held = now.Selected });
        }

        // The installs ILD made itself before it left installing to the store; the record has taken their versions over.
        public void RemoveOldInstalls(ManagedAgent agent)
        {
            Read(agent);
            if (!File.Exists(ManagedAgentVersions.FileOf(owner._dataRoot, agent))) return;
            try
            {
                var versions = ManagedAgentInstall.VersionsRoot(owner._dataRoot, agent);
                if (Directory.Exists(versions)) Directory.Delete(versions, recursive: true);
                File.Delete(ManagedAgentInstall.PointerFile(owner._dataRoot, agent));
                File.Delete(ManagedAgentInstall.PreviousFile(owner._dataRoot, agent));
                File.Delete(ManagedAgentInstall.HeldFile(owner._dataRoot, agent));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                owner._logger?.LogWarning(ex, "Could not remove ILD's old installs of {Agent}; a later pass tries again", agent.Key);
            }
        }

        private async Task<string> InStoreAsync(RunAgent agent, bool exact, CancellationToken ct)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(InstallTimeout);
            try
            {
                return await store.InstallAgentAsync(agent, exact, limit.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new InvalidOperationException($"The install of {agent.Agent.DisplayName} {agent.Version} timed out.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not InvalidOperationException and not OutOfMemoryException)
            {
                throw new InvalidOperationException($"{agent.Agent.DisplayName} {agent.Version} could not be installed: {ex.Message}", ex);
            }
        }
    }
}
