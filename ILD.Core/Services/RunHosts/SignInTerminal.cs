using Porta.Pty;

namespace ILD.Core.Services.RunHosts;

/// <summary>A sign-in terminal and the container it runs in; disposing it ends the terminal and removes the container.</summary>
public sealed class SignInTerminal(
    IPtyConnection pty,
    Func<string, CancellationToken, Task<string?>> readLogin,
    Func<Task> remove,
    Func<IReadOnlyList<string>, IReadOnlyList<string>, CancellationToken, Task<HomeSnapshot>>? snapshot = null,
    IReadOnlySet<string>? commands = null) : IAsyncDisposable
{
    private int _disposed;

    public IPtyConnection Pty => pty;

    /// <summary>The text of a login file in the CLI's home, by its path relative to it; null when it is not a regular file of a size worth reading.</summary>
    public Task<string?> ReadLoginAsync(string relativePath, CancellationToken ct) => readLogin(relativePath, ct);

    /// <summary>The listed files and folders of the CLI's home, none of them read through a link.</summary>
    public Task<HomeSnapshot> SnapshotAsync(IReadOnlyList<string> files, IReadOnlyList<string> folders, CancellationToken ct)
        => snapshot is null ? throw new NotSupportedException("This terminal's home cannot be read.") : snapshot(files, folders, ct);

    /// <summary>The paths of the executables on the PATH before the CLI ran, so of those a run has too.</summary>
    public IReadOnlySet<string> Commands => commands ?? new HashSet<string>();

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { pty.Dispose(); }
        finally { await remove(); }
    }
}
