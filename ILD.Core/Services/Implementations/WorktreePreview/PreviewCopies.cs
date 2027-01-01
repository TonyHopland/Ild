using System.Collections.Concurrent;
using System.Text;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

/// <summary>Where one throwaway copy keeps its state, and whose it is.</summary>
internal sealed record PreviewCopyPlace(Guid RunId, string StateDirectory, string SharedStateDirectory);

/// <summary>
/// The throwaway copies of previews. Each has a context of its own from <paramref name="newContext"/>, so its start and
/// teardown are a preview's while no surface of the worktrees' previews sees it.
/// </summary>
internal sealed class PreviewCopies(IRunWorkspace host, Func<PreviewCopyPlace, PreviewLifecycleContext> newContext, ILogger logger) : IDisposable
{
    private const int MaxLogBytes = 64 * 1024;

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
        var place = new PreviewCopyPlace(request.RunId, Path.Combine(root, "state"), host.PreviewStateDirectoryFor(worktree));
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

            // Stopped first, so the logs are complete.
            await copy.StopAsync();
            var log = await copy.ReadLogsAsync();
            await copy.DisposeAsync();
            var reason = ex.Message.Split('\n')[0].Trim();
            throw new PreviewCopyFailedException($"Preview profile '{request.ProfileName}' did not start: {reason}", log, ex);
        }
    }

    public async Task EndLeftBehindAsync(Guid runId, string worktreePath, CancellationToken cancellationToken)
    {
        await host.KillAllAsync(runId, cancellationToken);
        await host.DeleteAsync([CopiesDirectoryOf(PreviewPaths.Normalize(worktreePath))], cancellationToken);
    }

    public void Dispose()
    {
        foreach (var copy in _live.Keys)
            copy.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private sealed class Copy(PreviewCopies copies, PreviewLifecycleContext context, string root, string checkout) : IPreviewCopy
    {
        private int _disposed;

        public IReadOnlyDictionary<string, int> Ports { get; private set; } = new Dictionary<string, int>();

        public async Task StartAsync(PreviewCopyRequest request, CancellationToken cancellationToken)
        {
            var loaded = await context.Config.LoadAsync(checkout, cancellationToken);
            var lifecycle = context.For(checkout);
            await lifecycle.StartAsync(
                loaded, PreviewStartScope.Whole,
                new WorktreePreviewStartOptions(ProfileName: request.ProfileName, PackageFeeds: request.PackageFeeds),
                cancellationToken);
            Ports = lifecycle.Runtime!.Ports;
        }

        public async Task StopAsync()
        {
            if (context.Find(checkout)?.TakeRuntime() is not { } runtime)
                return;
            try
            {
                await context.RetireRuntimeAsync(runtime, CancellationToken.None);
            }
            finally
            {
                context.Ports.Release(runtime.Ports.Values);
            }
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
                await StopAsync();
                // Waits for a start still under way to take down what it launched.
                context.Dispose();
                if (!await copies.Host.DeleteAsync([root], CancellationToken.None))
                    copies.Logger.LogWarning("Could not remove the preview copy in {Root}", root);
                Directory.Delete(PreviewPaths.BuildLogDirectory(checkout), recursive: true);
            }
            catch (Exception ex)
            {
                // The check's result is what matters; a copy that cannot be cleaned up goes with its run.
                copies.Logger.LogWarning(ex, "Could not clean up the preview copy in {Root}", root);
            }
            finally
            {
                copies._live.TryRemove(this, out _);
            }
        }
    }

    private IRunWorkspace Host => host;
    private ILogger Logger => logger;
}
