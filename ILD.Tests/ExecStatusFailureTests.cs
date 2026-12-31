using System.Text.Json;
using ILD.Core.Services.RunHosts.Isolated;
using ILD.Core.Services.RunHosts.Kubernetes;
using Porta.Pty;

namespace ILD.Tests;

/// <summary>An exec whose exit status cannot be read ends as a lost connection; nothing waits on it forever.</summary>
public sealed class ExecStatusFailureTests
{
    private sealed class StubExec(Task<int?> status) : IExecStream
    {
        public Stream Stdout { get; } = new MemoryStream("out"u8.ToArray());
        public Stream? Stderr { get; } = new MemoryStream();
        public Task<int?> Status { get; } = status;
        public Task WriteStdinAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => Task.CompletedTask;
        public Task CloseStdinAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task ResizeAsync(int cols, int rows, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    public static TheoryData<bool> Failures => new() { false, true };

    private static Task<int?> StatusFailing(bool unreadable)
        => unreadable ? Task.FromException<int?>(new JsonException("not json")) : Task.FromResult<int?>(null);

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task A_command_whose_status_is_missing_or_unreadable_exits_as_a_lost_connection(bool unreadable)
    {
        var ct = TestContext.Current.CancellationToken;
        using var process = new ExecRunProcess(new StubExec(StatusFailing(unreadable)), "pod", "owner/id", redirectInput: false, (_, _) => Task.FromResult<string?>(null));

        await process.WaitForExitAsync(ct).WaitAsync(TestLimits.Wait, ct);

        Assert.Equal(ExecRunProcess.ConnectionLostExitCode, process.ExitCode);
        Assert.Equal("out", await process.StandardOutput.ReadToEndAsync(ct));
        Assert.Contains("connection", await process.StandardError.ReadToEndAsync(ct));
    }

    [Fact]
    public async Task A_command_ending_is_reported_though_the_cleanup_after_it_never_returns()
    {
        var ct = TestContext.Current.CancellationToken;
        using var process = new ExecRunProcess(new StubExec(Task.FromResult<int?>(0)), "pod", "owner/id", redirectInput: false, (_, _) => Task.FromResult<string?>(null),
            onExit: () => new TaskCompletionSource().Task);

        await process.WaitForExitAsync(ct).WaitAsync(TestLimits.Wait, ct);

        Assert.Equal(0, process.ExitCode);
    }

    [Fact]
    public async Task What_a_command_held_is_given_back_before_its_exit_is_reported_though_the_cleanup_never_returns()
    {
        var ct = TestContext.Current.CancellationToken;
        var released = false;
        using var process = new ExecRunProcess(new StubExec(Task.FromResult<int?>(0)), "pod", "owner/id", redirectInput: false, (_, _) => Task.FromResult<string?>(null),
            onExit: () => new TaskCompletionSource().Task, release: () => released = true);

        await process.WaitForExitAsync(ct).WaitAsync(TestLimits.Wait, ct);

        Assert.True(released);
    }

    [Fact]
    public async Task A_marked_command_that_has_exited_is_still_killed_and_reports_what_could_not_be_ended()
    {
        var ct = TestContext.Current.CancellationToken;
        using var process = new ExecRunProcess(new StubExec(Task.FromResult<int?>(0)), "pod", "owner/id", redirectInput: false,
            (_, _) => Task.FromResult<string?>("processes still running: 42"), marked: true);
        await process.WaitForExitAsync(ct).WaitAsync(TestLimits.Wait, ct);

        Assert.False(process.TryKill(out var failure));
        Assert.Equal("processes still running: 42", failure);
    }

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task A_terminal_whose_status_is_missing_or_unreadable_reports_its_exit(bool unreadable)
    {
        var raised = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var pty = new ExecPty(new StubExec(release.Task));
        pty.ProcessExited += (_, e) => raised.TrySetResult(e.ExitCode);

        if (unreadable) release.SetException(new JsonException("not json")); else release.SetResult(null);

        Assert.Equal(ExecRunProcess.ConnectionLostExitCode, await raised.Task.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken));
        Assert.Equal(ExecRunProcess.ConnectionLostExitCode, pty.ExitCode);
    }

    private sealed class EndlessExec : IExecStream
    {
        private readonly CancellationTokenSource _disposed = new();
        public Stream Stdout { get; }
        public Stream? Stderr => null;
        public Task<int?> Status { get; } = Task.FromResult<int?>(null);
        public TaskCompletionSource Backlogged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public EndlessExec() => Stdout = new Endless(_disposed.Token, Backlogged);
        public Task WriteStdinAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => Task.CompletedTask;
        public Task CloseStdinAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task ResizeAsync(int cols, int rows, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() => _disposed.Cancel();

        private sealed class Endless(CancellationToken disposed, TaskCompletionSource backlogged) : MemoryStream
        {
            private int _reads;

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (disposed.IsCancellationRequested) return ValueTask.FromResult(0);
                if (++_reads > ByteChannelStream.Capacity) backlogged.TrySetResult();
                buffer.Span[0] = (byte)'x';
                return ValueTask.FromResult(1);
            }
        }
    }

    [Fact]
    public async Task Closing_a_terminal_that_prints_faster_than_it_is_read_still_ends_it()
    {
        var raised = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var exec = new EndlessExec();
        var pty = new ExecPty(exec);
        pty.ProcessExited += (_, e) => raised.TrySetResult(e.ExitCode);
        await exec.Backlogged.Task.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);

        pty.Dispose();

        await raised.Task.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Ending_a_terminal_whose_exec_goes_on_closes_the_exec()
    {
        var exec = new EndlessExec();
        var pty = new ExecPty(exec, end: () => Task.CompletedTask) { CloseAfter = TimeSpan.FromMilliseconds(10) };
        var raised = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pty.ProcessExited += (_, _) => raised.TrySetResult();
        _ = pty.ReaderStream.CopyToAsync(Stream.Null, TestContext.Current.CancellationToken);

        await pty.EndAsync().WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);

        await raised.Task.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_status_that_is_not_json_reads_as_no_status()
    {
        using var error = new MemoryStream("not json"u8.ToArray());

        Assert.Null(await PodExec.ReadStatusAsync(error));
    }
}
