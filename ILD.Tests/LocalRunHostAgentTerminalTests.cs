using System.Diagnostics;
using ILD.Api.Services;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Local;
using ILD.Data.Enums;
using ILD.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Porta.Pty;

namespace ILD.Tests;

public sealed class LocalRunHostAgentTerminalTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ild-local-terminal-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static bool Alive(int pid)
    {
        // A zombie has ended and only waits to be collected.
        try { return !File.ReadAllText($"/proc/{pid}/stat").Contains(") Z ", StringComparison.Ordinal); }
        catch (IOException) { return false; }
    }

    // The shell goes on only once the child is sleep, so it has left the session: a shell that exits sooner takes
    // the terminal with it, and the hang-up ends a child that is still in it.
    private const string Child = "setsid sleep 300 < /dev/null > /dev/null 2>&1 & until grep -qx sleep /proc/$!/comm; do sleep 0.01; done; echo $! > child.pid.part && mv child.pid.part child.pid; ";

    private async Task<(AgentTerminal Terminal, int Child)> OpenAsync(string script)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "needs Linux with setsid");
        var psi = new ProcessStartInfo("/bin/sh") { WorkingDirectory = _dir };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(script);
        var terminal = await LocalRunHost.Shared.OpenAgentTerminalAsync(
            RunCommand.Agent(psi, Guid.NewGuid(), null, NetworkMode.Monitor, null), 80, 24, TestContext.Current.CancellationToken);
        var pidFile = Path.Combine(_dir, "child.pid");
        await EgressProxyTests.WaitUntilAsync(() => File.Exists(pidFile));
        return (terminal, int.Parse(await File.ReadAllTextAsync(pidFile, TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task A_lost_connection_ends_what_the_CLI_started_and_lets_the_CLI_exit_cleanly()
    {
        var (terminal, child) = await OpenAsync($"trap 'sleep 0.2; echo saved > goodbye; exit 0' HUP; {Child}while :; do sleep 0.05; done");
        var (server, client) = WebSocketPair.Create();
        var bridged = PtyWebSocketBridge.RunAsync(
            server, new PtyOptions { App = "/bin/sh" }, NullLogger.Instance, TestContext.Current.CancellationToken,
            spawn: (_, _) => Task.FromResult(terminal.Pty));

        client.Abort();
        await bridged.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);
        await terminal.EndAsync();

        Assert.True(File.Exists(Path.Combine(_dir, "goodbye")));
        await EgressProxyTests.WaitUntilAsync(() => !Alive(child));
    }

    [Fact]
    public async Task Without_proc_a_CLI_that_ignores_the_hang_up_is_killed_with_its_tree()
    {
        var (terminal, child) = await OpenAsync("trap '' HUP; sleep 300 & echo $! > child.pid.part && mv child.pid.part child.pid; wait");
        var cli = terminal.Pty.Pid;

        LocalRunHost.EndLocal(terminal.Pty, cli, "no-mark", hasProc: false, killGrace: TimeSpan.FromMilliseconds(200));

        await EgressProxyTests.WaitUntilAsync(() => !Alive(child) && !Alive(cli));
        terminal.Pty.Dispose();
    }

    [Theory]
    [InlineData("ild-no-such-cli")]
    [InlineData("/ild/no/such/cli")]
    public async Task A_CLI_that_is_not_installed_is_reported_as_the_terminal_opens(string command)
    {
        var psi = new ProcessStartInfo(command) { WorkingDirectory = _dir };

        var missing = await Assert.ThrowsAsync<IOException>(() => LocalRunHost.Shared.OpenAgentTerminalAsync(
            RunCommand.Agent(psi, Guid.NewGuid(), null, NetworkMode.Monitor, null), 80, 24, TestContext.Current.CancellationToken));

        Assert.Contains(command, missing.Message);
    }

    [Fact]
    public async Task A_process_that_cannot_be_ended_is_reported_though_no_later_pass_finds_it()
    {
        var (terminal, child) = await OpenAsync(Child);
        var mark = (await File.ReadAllTextAsync($"/proc/{child}/environ", TestContext.Current.CancellationToken))
            .Split('\0').Single(e => e.StartsWith(AgentTerminalMark.Variable + "=", StringComparison.Ordinal)).Split('=')[1];

        // As a tree with a process of another user in it: the rest is ended and that one is not found again.
        var failed = Assert.Throws<IOException>(() => LocalRunHost.EndLocal(terminal.Pty, terminal.Pty.Pid, mark, hasProc: true, killTree: id =>
        {
            using var process = Process.GetProcessById(id);
            process.Kill();
            throw new AggregateException("Not all processes in process tree could be terminated.");
        }));

        Assert.Contains($"process {child}", failed.Message);
        terminal.Pty.Dispose();
    }

    [Fact]
    public async Task Ending_a_terminal_whose_CLI_exited_by_itself_ends_what_it_left_running()
    {
        var (terminal, child) = await OpenAsync(Child);
        Assert.True(terminal.Pty.WaitForExit((int)TestLimits.Wait.TotalMilliseconds));

        await terminal.EndAsync();

        await EgressProxyTests.WaitUntilAsync(() => !Alive(child));
        terminal.Pty.Dispose();
    }
}
