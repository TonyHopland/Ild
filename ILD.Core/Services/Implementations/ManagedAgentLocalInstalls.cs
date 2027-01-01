using System.Text.Json;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Interfaces;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

public sealed partial class ManagedAgentService
{
    /// <summary>ILD's own installs on its own machine, under <c>dotnet run</c>: npm or a release download, and <c>--version</c>.</summary>
    private sealed class LocalInstalls(ManagedAgentService owner) : IInstalls
    {
        public bool Offered => true;

        public string? Previous(ManagedAgent agent) => ReadPrevious(agent)?.Version;

        public string? Held(ManagedAgent agent) => ReadHeld(agent);

        public void LiftHold(ManagedAgent agent) => TryDeleteFile(ManagedAgentInstall.HeldFile(owner._dataRoot, agent));

        public async Task InstallAsync(ManagedAgent agent, string version, CancellationToken ct)
            => SwapIn(agent, await InstallToVersionDirAsync(agent, version, ct));

        public Task RollbackAsync(ManagedAgent agent, CancellationToken ct)
        {
            var previous = ReadPrevious(agent)!;

            // Like a manual update, this does not wait for the agent to be idle: a run in
            // progress keeps the install dir it started in, and the dir rolled back from is
            // left for the next swap's cleanup rather than deleted under it.
            var currentId = ManagedAgentInstall.CurrentVersionId(owner._dataRoot, agent);
            if (currentId is not null && InstalledVersionIn(agent, currentId) is { } rolledBackFrom)
                WriteFileAtomically(ManagedAgentInstall.HeldFile(owner._dataRoot, agent), JsonSerializer.Serialize(new HeldMarker(rolledBackFrom)));

            SwapActiveVersion(agent, previous.VersionId);
            TryDeleteFile(ManagedAgentInstall.PreviousFile(owner._dataRoot, agent));
            return Task.CompletedTask;
        }

        public void RemoveOldInstalls(ManagedAgent agent) => PruneOldVersionsWhenIdle(agent);

        private sealed record PreviousMarker(string? VersionId);

        private sealed record PreviousInstall(string VersionId, string? Version);

        private sealed record HeldMarker(string? Version);

        /// <summary>A marker's contents, whether or not what it names is still intact.</summary>
        private static T? ReadMarker<T>(string path) where T : class
        {
            try
            {
                return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) : null;
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <summary>
        /// The install a rollback would switch back to, or null when there is none or it is no longer
        /// intact. The id is checked as a plain version dir name before it becomes a path, the
        /// install must still have its binary, and it is not the active one. Its version is null when
        /// the install does not say which it is: it is still kept for runs launched from it, but a
        /// rollback to it cannot be offered.
        /// </summary>
        private PreviousInstall? ReadPrevious(ManagedAgent agent)
        {
            if (ReadMarker<PreviousMarker>(ManagedAgentInstall.PreviousFile(owner._dataRoot, agent)) is not { VersionId: { } versionId }
                || !Guid.TryParseExact(versionId, "N", out _)
                || versionId == ManagedAgentInstall.CurrentVersionId(owner._dataRoot, agent))
            {
                return null;
            }

            var binary = ManagedAgentInstall.BinaryIn(ManagedAgentInstall.VersionDir(owner._dataRoot, agent, versionId), agent);
            return File.Exists(binary)
                ? new PreviousInstall(versionId, InstalledVersionIn(agent, versionId))
                : null;
        }

        /// <summary>The version a rollback left, which auto-update must get past; null when nothing is held.</summary>
        private string? ReadHeld(ManagedAgent agent)
            => ReadMarker<HeldMarker>(ManagedAgentInstall.HeldFile(owner._dataRoot, agent)) is { Version: { } version }
                && StableVersionRegex().IsMatch(version)
                ? version
                : null;

        private string? InstalledVersionIn(ManagedAgent agent, string versionId)
            => ParseVersion(ManagedAgentInstall.VersionRecordedIn(ManagedAgentInstall.VersionDir(owner._dataRoot, agent, versionId), agent));

        /// <summary>
        /// Names the install that was active before a swap as the one a rollback returns to (and the
        /// one kept for runs launched from it), or clears the marker when that install is gone or is
        /// the same version as the new one.
        /// </summary>
        private void RecordPrevious(ManagedAgent agent, string? previousVersionId, string versionId)
        {
            var markerPath = ManagedAgentInstall.PreviousFile(owner._dataRoot, agent);
            if (previousVersionId is null || previousVersionId == versionId
                || !File.Exists(ManagedAgentInstall.BinaryIn(ManagedAgentInstall.VersionDir(owner._dataRoot, agent, previousVersionId), agent))
                || (InstalledVersionIn(agent, previousVersionId) is { } previousVersion && previousVersion == InstalledVersionIn(agent, versionId)))
            {
                TryDeleteFile(markerPath);
                return;
            }

            WriteFileAtomically(markerPath, JsonSerializer.Serialize(new PreviousMarker(previousVersionId)));
        }

        /// <summary>
        /// Installs <paramref name="version"/> (an exact version, or <c>latest</c>) into a fresh version dir,
        /// closed to the agent for writes, and returns its id. The pointer is not touched; a failed or
        /// cancelled install leaves nothing behind.
        /// </summary>
        private async Task<string> InstallToVersionDirAsync(ManagedAgent agent, string version, CancellationToken ct)
        {
            var versionId = Guid.NewGuid().ToString("N");
            var versionDir = ManagedAgentInstall.VersionDir(owner._dataRoot, agent, versionId);
            Directory.CreateDirectory(versionDir);

            try
            {
                if (agent.Release is { } release)
                {
                    using var releaseTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    releaseTimeout.CancelAfter(InstallTimeout);
                    try
                    {
                        await owner.InstallReleaseAsync(agent, release, version, versionDir, releaseTimeout.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new InvalidOperationException($"The download of {agent.DisplayName} {version} timed out.");
                    }
                    owner._logger?.LogInformation("Installed managed agent {Agent} version dir {VersionId} from its release", agent.Key, versionId);
                    return versionId;
                }

                var package = agent.NpmPackage ?? throw new InvalidOperationException($"{agent.DisplayName} has neither an npm package nor a release.");
                var spec = $"{package}@{version}";
                // npm 12 skips dependency install scripts unless the project's
                // package.json approves them, and the agent CLIs need their own
                // postinstall to work. Approve exactly the agent package, nothing
                // it depends on.
                File.WriteAllText(
                    Path.Combine(versionDir, "package.json"),
                    JsonSerializer.Serialize(new { allowScripts = new Dictionary<string, bool> { [package] = true } }));

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(InstallTimeout);

                ProcessResult result;
                try
                {
                    // Install into versionDir/node_modules via --prefix. Run with the
                    // install dir as cwd (outside the app repo) so npm doesn't pick up
                    // the repo's workspace config.
                    result = await owner._runner.RunAsync(
                        "npm",
                        ["install", spec, "--prefix", versionDir, "--no-audit", "--no-fund", "--no-package-lock"],
                        workingDirectory: versionDir,
                        ct: cts.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new InvalidOperationException($"npm install of {spec} timed out.");
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or System.IO.FileNotFoundException)
                {
                    throw new InvalidOperationException($"npm is not available to install {spec}: {ex.Message}");
                }

                if (!result.Success)
                    throw new InvalidOperationException($"npm install of {spec} failed (exit {result.ExitCode}): {FirstNonEmpty(result.StdErr, result.StdOut)}");

                var binary = ManagedAgentInstall.BinaryIn(versionDir, agent);
                if (!File.Exists(binary))
                    throw new InvalidOperationException($"npm install of {spec} did not produce the expected '{agent.BinaryName}' binary.");

                owner._logger?.LogInformation("Installed managed agent {Agent} version dir {VersionId} from {Spec}", agent.Key, versionId, spec);
            }
            catch
            {
                TryDeleteDirectory(versionDir);
                throw;
            }

            return versionId;
        }

        /// <summary>
        /// Makes <paramref name="versionId"/> the active version, remembers the one it replaced as the
        /// rollback target, and removes older installs if nothing is using the agent. A swap that
        /// fails removes the new install.
        /// </summary>
        private void SwapIn(ManagedAgent agent, string versionId)
        {
            var previousVersionId = ManagedAgentInstall.CurrentVersionId(owner._dataRoot, agent);
            try
            {
                SwapActiveVersion(agent, versionId);
            }
            catch
            {
                TryDeleteDirectory(ManagedAgentInstall.VersionDir(owner._dataRoot, agent, versionId));
                throw;
            }

            // The switch has happened; failing to note the rollback target must not report the update as failed.
            try
            {
                RecordPrevious(agent, previousVersionId, versionId);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                owner._logger?.LogWarning(ex, "Could not record the previous version of managed agent {Agent}; it cannot be rolled back to", agent.Key);
            }
            PruneOldVersionsWhenIdle(agent);
        }

        /// <summary>
        /// Atomically point the agent at <paramref name="versionId"/> by overwriting
        /// the pointer file via a single rename — the swap either fully happens or
        /// not at all, so a reader never sees a half-written pointer.
        /// </summary>
        private void SwapActiveVersion(ManagedAgent agent, string versionId)
            => WriteFileAtomically(ManagedAgentInstall.PointerFile(owner._dataRoot, agent), versionId);

        /// <summary>
        /// Replaces <paramref name="path"/> through a temp file and a single rename, so a reader
        /// never sees a half-written file.
        /// </summary>
        private static void WriteFileAtomically(string path, string contents)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = Path.Combine(Path.GetDirectoryName(path)!, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(tmp, contents);
            File.Move(tmp, path, overwrite: true);
        }

        /// <summary>
        /// Deletes every install but the active one and the one a rollback would return to, while no
        /// run or terminal is using the agent. A process resolves its binary inside
        /// <c>versions/&lt;id&gt;</c> when it starts and these agents are Node apps that lazily
        /// <c>require()</c> files from there, so deleting the folder of a running one would break
        /// it. The idle check and the delete share the lock that starting a run takes, so none can
        /// start halfway through; what is kept because the agent was busy goes at a later call.
        /// </summary>
        private void PruneOldVersionsWhenIdle(ManagedAgent agent)
        {
            void Prune()
            {
                var versionsRoot = ManagedAgentInstall.VersionsRoot(owner._dataRoot, agent);
                // Without a readable pointer there is no telling which install is the live one.
                if (!Directory.Exists(versionsRoot) || ManagedAgentInstall.CurrentVersionId(owner._dataRoot, agent) is not { } current) return;

                var keep = new HashSet<string>(StringComparer.Ordinal) { current };
                if (ReadPrevious(agent) is { } previous) keep.Add(previous.VersionId);
                foreach (var dir in Directory.EnumerateDirectories(versionsRoot))
                {
                    if (!keep.Contains(Path.GetFileName(dir))) TryDeleteDirectory(dir);
                }
            }

            if (owner._usage is null) Prune();
            else owner._usage.TryRunWhenIdle(agent.Key, Prune);
        }

        public async Task<string?> SelectedAsync(ManagedAgent agent, CancellationToken ct)
        {
            var command = ManagedAgentInstall.ResolveCommand(agent, owner._dataRoot);
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(VersionLookupTimeout);
                var result = await owner._runner.RunAsync(command, ["--version"], ct: cts.Token);
                if (!result.Success) return null;
                var version = ParseVersion(result.StdOut) ?? ParseVersion(result.StdErr);
                // Below the oldest launchable version counts as not installed, so it gets replaced.
                return version is not null && agent.MinimumVersion is { } minimum && IsNewer(minimum, version) ? null : version;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Binary missing or unreadable — report "not installed" rather than failing the page.
                return null;
            }
        }

        private void TryDeleteFile(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex)
            {
                owner._logger?.LogWarning(ex, "Failed to remove managed-agent file {Path}", path);
            }
        }

        private void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            }
            catch (Exception ex)
            {
                owner._logger?.LogWarning(ex, "Failed to remove managed-agent directory {Path}", path);
            }
        }
    }
}
