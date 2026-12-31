using System.Text;

namespace ILD.Core.Services.RunHosts.Isolated;

/// <summary>A command running in a run's pod or container, over one exec stream. A stream that ends without an exit status is a command that failed.</summary>
internal sealed class ExecRunProcess : IRunProcess
{
    /// <summary>What <see cref="ExitCode"/> is when the stream to the run ended before the command reported how it did.</summary>
    internal const int ConnectionLostExitCode = -1;

    private static int _nextId;

    private readonly IExecStream _exec;
    private readonly string _where;
    private readonly Func<string, CancellationToken, Task<string?>> _kill;
    private readonly bool _marked;
    private readonly ByteChannelStream _stdout = new();
    private readonly ByteChannelStream _stderr = new();
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _exitCode;

    private readonly Func<Task>? _onExit;
    private readonly Action? _release;
    private readonly Func<DateTimeOffset, CancellationToken, Task<RunTermination?>>? _readTermination;
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    private volatile bool _killRequested;

    /// <param name="onExit">Called once the command has ended, whatever way it did.</param>
    /// <param name="release">Called, before the exit is reported, to give back what the command held for others to find free once it has ended.</param>
    /// <param name="kill">Returns null once the command is gone, else why that is not known.</param>
    /// <param name="marked">The command may leave processes running after it exits, which a kill still has to end.</param>
    public ExecRunProcess(IExecStream exec, string where, string commandId, bool redirectInput, Func<string, CancellationToken, Task<string?>> kill, Func<Task>? onExit = null, Func<DateTimeOffset, CancellationToken, Task<RunTermination?>>? readTermination = null, Action? release = null, bool marked = false)
    {
        _marked = marked;
        _release = release;
        _onExit = onExit;
        _readTermination = readTermination;
        _exec = exec;
        _where = where;
        CommandId = commandId;
        _kill = kill;
        Id = Interlocked.Increment(ref _nextId);
        StandardOutput = new StreamReader(_stdout, Encoding.UTF8);
        StandardError = new StreamReader(_stderr, Encoding.UTF8);
        StandardInput = redirectInput
            ? new StreamWriter(new StdinStream(exec), new UTF8Encoding(false)) { AutoFlush = true }
            : StreamWriter.Null;
        _ = Task.Run(PumpAsync);
    }

    /// <summary>The name the command records its process group under in the run.</summary>
    public string CommandId { get; }

    public int Id { get; }
    public StreamReader StandardOutput { get; }
    public StreamReader StandardError { get; }
    public StreamWriter StandardInput { get; }
    public RunTermination? Termination { get; private set; }

    public bool HasExited => _exited.Task.IsCompleted;

    public int ExitCode => HasExited ? _exitCode : throw new InvalidOperationException("the command has not exited");

    public Task WaitForExitAsync(CancellationToken ct = default) => _exited.Task.WaitAsync(ct);

    public bool TryKill() => TryKill(out _);

    public bool TryKill(out string? failure)
    {
        failure = null;
        if (HasExited && !_marked) return true;
        _killRequested = true;
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            failure = _kill(CommandId, limit.Token).GetAwaiter().GetResult();
            if (failure is null) return true;
        }
        catch (Exception ex)
        {
            failure = ex.Message;
        }
        return HasExited && !_marked;
    }

    private async Task PumpAsync()
    {
        int? status = null;
        try
        {
            var stdout = Forward(_exec.Stdout, _stdout);
            var stderr = _exec.Stderr is null ? Task.CompletedTask : Forward(_exec.Stderr, _stderr);
            status = await _exec.Status;
            await Task.WhenAll(stdout, stderr);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A status that cannot be read is a lost connection.
            status = null;
        }
        finally
        {
            if (status is null)
                await AppendNoticeAsync(Encoding.UTF8.GetBytes($"the connection to the run's {_where} ended before the command did\n"));
            _exitCode = status ?? ConnectionLostExitCode;
            Termination = await ReadTerminationAsync(status);
            _stdout.Complete();
            _stderr.Complete();
            // What the command held is given back before the exit is reported, so a launch that follows it finds that free; the files it left
            // are cleaned up after, and a cleanup that stalls holds nobody.
            _release?.Invoke();
            _exited.TrySetResult();
            if (_onExit is not null) await _onExit();
        }
    }

    // 137 is a command that was killed; the connection lost says nothing. Either may be the container ending, which only the host can tell.
    private async Task<RunTermination?> ReadTerminationAsync(int? status)
    {
        if (_readTermination is null || _killRequested || status is not (null or KilledExitCode)) return null;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            return await _readTermination(_startedAt, limit.Token);
        }
        catch (Exception)
        {
            // Why it ended is a courtesy to the reader: the command's own exit stands when the host cannot say.
            return null;
        }
    }

    internal const int KilledExitCode = 137;

    private static async Task Forward(Stream from, ByteChannelStream to)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            int read;
            while ((read = await from.ReadAsync(buffer)) > 0)
                await to.AppendAsync(buffer.AsMemory(0, read));
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or System.Net.WebSockets.WebSocketException)
        {
            // The connection broke: the status says it, or its absence does.
        }
    }

    // A notice the reader may never collect must not hold the process open.
    private async Task AppendNoticeAsync(byte[] notice)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try { await _stderr.AppendAsync(notice, limit.Token); }
        catch (OperationCanceledException) { }
    }

    public void Dispose()
    {
        _exec.Dispose();
        _stdout.Dispose();
        _stderr.Dispose();
    }

    private sealed class StdinStream(IExecStream exec) : Stream
    {
        public override void Write(byte[] buffer, int offset, int count)
            => exec.WriteStdinAsync(buffer.AsMemory(offset, count), CancellationToken.None).GetAwaiter().GetResult();

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => exec.WriteStdinAsync(buffer.AsMemory(offset, count), cancellationToken);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => new(exec.WriteStdinAsync(buffer, cancellationToken));

        protected override void Dispose(bool disposing)
        {
            if (!disposing) return;
            try { exec.CloseStdinAsync().GetAwaiter().GetResult(); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or System.Net.WebSockets.WebSocketException or InvalidOperationException) { }
            base.Dispose(disposing);
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
