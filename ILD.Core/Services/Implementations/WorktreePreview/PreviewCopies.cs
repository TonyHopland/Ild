using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

/// <summary>Where one throwaway copy keeps its state, and whose it is.</summary>
internal sealed record PreviewCopyPlace(Guid RunId, Guid ExecutionId, string StateDirectory, string SharedStateDirectory);

/// <summary>
/// The throwaway copies of previews. Each has a context of its own from <paramref name="newContext"/>, so its start and
/// teardown are a preview's while no surface of the worktrees' previews sees it.
/// </summary>
internal sealed class PreviewCopies(IRunWorkspace host, Func<PreviewCopyPlace, PreviewLifecycleContext> newContext, ILogger logger) : IDisposable
{
    private const int MaxLogBytes = 64 * 1024;

    // How long a shutdown waits for the checks that hold a copy to end.
    private static readonly TimeSpan ShutdownWait = TimeSpan.FromSeconds(30);

    // A clone that borrows the worktree's objects, the ones of its uncommitted tree included, and checks that tree out.
    private const string CheckoutScript = """
        set -e
        rm -rf -- "$2"
        mkdir -p -- "$(dirname -- "$2")"
        git clone --quiet --shared --no-checkout -- "$1" "$2"
        cd -- "$2"
        git read-tree -u --reset "$3"
        """;

    private readonly ConcurrentDictionary<Copy, byte> _live = new();

    private string CopiesDirectoryOf(string worktreePath) => Path.Combine(host.PreviewStateDirectoryFor(worktreePath), "checks");

    public async Task<IPreviewCopy> StartAsync(PreviewCopyRequest request, CancellationToken cancellationToken)
    {
        var worktree = PreviewPaths.Normalize(request.WorktreePath);
        var root = Path.Combine(CopiesDirectoryOf(worktree), request.ExecutionId.ToString("N"));
        var checkout = PreviewPaths.Normalize(Path.Combine(root, "tree"));
        var place = new PreviewCopyPlace(request.RunId, request.ExecutionId, Path.Combine(root, "state"), host.PreviewStateDirectoryFor(worktree));
        var copy = new Copy(this, newContext(place), root, checkout);
        _live[copy] = 0;
        try
        {
            await host.CreateDirectoryAsync(PreviewPaths.NpmCacheOf(place.SharedStateDirectory), cancellationToken);
            var cloned = await host.RunToolAsync(
                worktree, "/bin/sh", ["-c", CheckoutScript, "sh", worktree, checkout, request.Tree], ct: cancellationToken);
            if (!cloned.Success)
                throw new InvalidOperationException($"The tree could not be checked out: {cloned.StdErr.Trim()}");
            await copy.StartAsync(request, cancellationToken);
            return copy;
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
            {
                await copy.DisposeAsync();
                throw;
            }

            var log = await copy.ReadLogsAsync();
            await copy.DisposeAsync();
            var reason = ex.Message.Split('\n')[0].Trim();
            throw new PreviewCopyFailedException($"Preview profile '{request.ProfileName}' did not start: {reason}", log, ex);
        }
    }

    public async Task EndLeftBehindAsync(Guid runId, Guid executionId, string worktreePath, CancellationToken cancellationToken)
    {
        var root = Path.Combine(CopiesDirectoryOf(PreviewPaths.Normalize(worktreePath)), executionId.ToString("N"));
        // The folder is made before anything of the copy starts.
        if (!await host.DirectoryExistsAsync(root, cancellationToken))
            return;
        await host.KillPreviewCopyAsync(runId, executionId, cancellationToken);
        if (!await host.DeleteAsync([root], cancellationToken))
            logger.LogWarning("Could not remove the preview copy in {Root}", root);
        DeleteLogs(Path.Combine(root, "tree"));
    }

    private static void DeleteLogs(string checkout)
    {
        var directory = PreviewPaths.BuildLogDirectory(PreviewPaths.Normalize(checkout));
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
    }

    // The checks using a copy are told to end and waited for first: one whose services went away under it would
    // otherwise store that as its result.
    public void Dispose()
    {
        var live = _live.Keys.ToList();
        foreach (var copy in live)
            copy.Stop();
        Task.WhenAll(live.Select(copy => copy.Gone)).Wait(ShutdownWait);
        foreach (var copy in _live.Keys)
            copy.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private sealed class Copy(PreviewCopies copies, PreviewLifecycleContext context, string root, string checkout) : IPreviewCopy
    {
        private readonly CancellationTokenSource _stopping = new();
        private readonly TaskCompletionSource _gone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _disposed;

        public CancellationToken Stopping => _stopping.Token;

        public Task Gone => _gone.Task;

        public void Stop() => _stopping.Cancel();

        public IReadOnlyDictionary<string, int> Ports { get; private set; } = new Dictionary<string, int>();

        public async Task StartAsync(PreviewCopyRequest request, CancellationToken cancellationToken)
        {
            // The definition the result is stored under, not what the checked out file says by now.
            var profile = JsonSerializer.Deserialize<PreviewProfileConfig>(request.ProfileDefinition)!;
            var config = new IldWorkspaceConfig { Preview = new PreviewRootConfig { Profiles = { [request.ProfileName] = profile } } };
            var loaded = new LoadedPreviewConfig(true, checkout, Path.Combine(checkout, PreviewConfigLoader.ConfigFileName), config, null);
            var lifecycle = context.For(checkout);
            using var stoppable = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Stopping);
            await lifecycle.StartAsync(
                loaded, PreviewStartScope.Whole,
                new WorktreePreviewStartOptions(ProfileName: request.ProfileName, PackageFeeds: request.PackageFeeds),
                stoppable.Token);
            Ports = lifecycle.Runtime!.Ports;
        }

        public async Task<string> ReadLogsAsync()
        {
            var directory = PreviewPaths.BuildLogDirectory(checkout);
            var install = Path.Combine(directory, "install.log");
            var services = Directory.GetFiles(directory, "*.log").Where(path => path != install).Order(StringComparer.Ordinal).ToList();
            var text = new StringBuilder();
            foreach (var path in services.Count > 0 ? services : [install])
            {
                if (!File.Exists(path))
                    continue;
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (stream.Length > MaxLogBytes)
                    stream.Seek(-MaxLogBytes, SeekOrigin.End);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                text.Append("--- ").Append(Path.GetFileName(path)).Append(" ---\n").Append(await reader.ReadToEndAsync()).Append('\n');
            }
            return text.ToString();
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            try
            {
                if (context.Find(checkout)?.TakeRuntime() is { } runtime)
                    await context.RetireRuntimeAsync(runtime, CancellationToken.None);
                // Waits for a start still under way to take down what it launched.
                context.Dispose();
                if (!await copies.Host.DeleteAsync([root], CancellationToken.None))
                    copies.Logger.LogWarning("Could not remove the preview copy in {Root}", root);
                DeleteLogs(checkout);
            }
            catch (Exception ex)
            {
                // The check's result is what matters; a copy that cannot be cleaned up goes with its run.
                copies.Logger.LogWarning(ex, "Could not clean up the preview copy in {Root}", root);
            }
            finally
            {
                context.Ports.Release();
                copies._live.TryRemove(this, out _);
                _gone.TrySetResult();
            }
        }
    }

    private IRunWorkspace Host => host;
    private ILogger Logger => logger;
}
