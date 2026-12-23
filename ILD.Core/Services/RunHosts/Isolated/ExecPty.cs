using Porta.Pty;

namespace ILD.Core.Services.RunHosts.Isolated;

/// <summary>A terminal in a run (an exec with a TTY) behind the interface the terminal bridge reads and writes.</summary>
internal sealed class ExecPty : IPtyConnection
{
    private readonly IExecStream _exec;
    private readonly ByteChannelStream _output = new();
    private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly OutputStream _input;
    private readonly Action? _onExit;
    private readonly Func<Task>? _end;
    private int _exitRaised;
    private Task? _ending;

    /// <param name="onExit">Runs once when the terminal has ended, however it ended.</param>
    /// <param name="end">Ends what the terminal left running; called when it is closed before its shell exited by itself.</param>
    public ExecPty(IExecStream exec, Action? onExit = null, Func<Task>? end = null)
    {
        _exec = exec;
        _onExit = onExit;
        _end = end;
        _input = new OutputStream(exec);
        _ = Task.Run(PumpAsync);
    }

    public event EventHandler<PtyExitedEventArgs>? ProcessExited;

    public Stream ReaderStream => _output;
    public Stream WriterStream => _input;
    public bool SupportsCancellableRead => true;
    public int Pid => 0;
    public int ExitCode => _exited.Task.IsCompleted ? _exited.Task.Result : 0;

    public bool WaitForExit(int milliseconds)
        => _exited.Task.Wait(milliseconds);

    public void Kill() => Close();

    public void Resize(int cols, int rows)
        => _exec.ResizeAsync(cols, rows).GetAwaiter().GetResult();

    public void Dispose() => Close();

    /// <summary>Ends what the terminal runs, once, and completes when that is done; the output goes on until the exec ends with it.</summary>
    public Task EndAsync()
    {
        lock (_exited)
            return _ending ??= _end is null ? Task.CompletedTask : Task.Run(EndAndCloseAsync);
    }

    /// <summary>How long an ended terminal's exec has to end by itself.</summary>
    internal TimeSpan CloseAfter { get; init; } = TimeSpan.FromSeconds(5);

    // An exec that outlives the end, as one whose wrapper is stuck setting up does, is closed.
    private async Task EndAndCloseAsync()
    {
        try
        {
            await _end!();
        }
        finally
        {
            if (await Task.WhenAny(_exited.Task, Task.Delay(CloseAfter)) != _exited.Task)
                _exec.Dispose();
        }
    }

    private void Close()
    {
        var exitedByItself = _exited.Task.IsCompletedSuccessfully && _exited.Task.Result != ExecRunProcess.ConnectionLostExitCode;
        _exec.Dispose();
        _output.Dispose();
        if (!exitedByItself)
            _ = EndAsync();
    }

    // Porta.Pty constructs these itself; its constructor is internal.
    private static PtyExitedEventArgs ExitedWith(int code)
        => (PtyExitedEventArgs)Activator.CreateInstance(
            typeof(PtyExitedEventArgs), System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null, [code], null)!;

    private async Task PumpAsync()
    {
        int? status = null;
        try
        {
            var buffer = new byte[16 * 1024];
            try
            {
                int read;
                while ((read = await _exec.Stdout.ReadAsync(buffer)) > 0)
                    await _output.AppendAsync(buffer.AsMemory(0, read));
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or System.Net.WebSockets.WebSocketException)
            {
                // Read as the end of the terminal.
            }

            status = await _exec.Status;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A status that cannot be read is a lost connection.
        }
        finally
        {
            var code = status ?? ExecRunProcess.ConnectionLostExitCode;
            _exited.TrySetResult(code);
            _output.Complete();
            if (Interlocked.Exchange(ref _exitRaised, 1) == 0)
            {
                _onExit?.Invoke();
                ProcessExited?.Invoke(this, ExitedWith(code));
            }
        }
    }

    private sealed class OutputStream(IExecStream exec) : Stream
    {
        public override void Write(byte[] buffer, int offset, int count)
            => exec.WriteStdinAsync(buffer.AsMemory(offset, count), CancellationToken.None).GetAwaiter().GetResult();

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => exec.WriteStdinAsync(buffer.AsMemory(offset, count), cancellationToken);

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
