using System.Diagnostics;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Isolated;

namespace ILD.Tests;

public sealed class AgentTerminalScriptTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("ild-terminal-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    // As the host runs them, with the run's process directory moved under the test's.
    private async Task RunAsync(string starter, string script, params string[] arguments)
    {
        var psi = new ProcessStartInfo(starter) { WorkingDirectory = _directory };
        if (starter == "setsid") { psi.ArgumentList.Add("-w"); psi.ArgumentList.Add("sh"); }
        foreach (var argument in (string[])["-c", script.Replace(RunPaths.ProcessDirectory, _directory), "sh", .. arguments])
            psi.ArgumentList.Add(argument);
        psi.Environment.Remove("HTTP_PROXY");
        using var process = Process.Start(psi)!;
        await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Ending_a_terminal_kills_what_carries_its_mark_in_a_session_of_its_own()
    {
        if (!OperatingSystem.IsLinux()) return;
        Process Start(string mark)
        {
            var psi = new ProcessStartInfo("setsid");
            psi.ArgumentList.Add("sleep");
            psi.ArgumentList.Add("300");
            psi.Environment[ProcessMark.Variable] = mark;
            return Process.Start(psi)!;
        }
        var run = Guid.NewGuid().ToString("N");
        using var marked = Start($"{run}/terminal-1");
        using var other = Start($"{run}/terminal-10");

        try
        {
            await RunAsync("sh", ExecRunHost.EndTerminalScript, $"{run}/terminal-1");

            await marked.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);
            Assert.False(other.HasExited);
        }
        finally
        {
            if (!marked.HasExited) marked.Kill();
            other.Kill();
        }
    }

    [Fact]
    public async Task Ending_a_terminal_kills_what_was_started_while_its_processes_were_being_looked_for()
    {
        if (!OperatingSystem.IsLinux()) return;
        var mark = $"{Guid.NewGuid():N}/terminal-1";
        // The script runs tr on each process it lists, so this one starts its process once the list is made.
        var late = Path.Combine(_directory, "late.pid");
        var tr = Path.Combine(_directory, "tr");
        File.WriteAllText(tr, $"""
            #!/bin/sh
            if [ ! -e {late} ]; then {ProcessMark.Variable}={mark} setsid sleep 300 > /dev/null 2>&1 & echo $! > {late}; fi
            PATH=/usr/bin:/bin exec tr "$@"
            """);
        File.SetUnixFileMode(tr, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        // The one that would have started it: a pass that kills something is followed by another.
        var psi = new ProcessStartInfo("setsid");
        psi.ArgumentList.Add("sleep");
        psi.ArgumentList.Add("300");
        psi.Environment[ProcessMark.Variable] = mark;
        using var first = Process.Start(psi)!;

        await RunAsync("sh", $"PATH={_directory}:$PATH\n" + ExecRunHost.EndTerminalScript, mark);

        var stat = $"/proc/{File.ReadAllText(late).Trim()}/stat";
        try
        {
            // A zombie has ended and only waits to be collected.
            await EgressProxyTests.WaitUntilAsync(() => !File.Exists(stat) || File.ReadAllText(stat).Contains(") Z "));
        }
        finally
        {
            if (File.Exists(stat) && !File.ReadAllText(stat).Contains(") Z ")) Process.GetProcessById(int.Parse(File.ReadAllText(late))).Kill();
        }
    }

    [Fact]
    public async Task Ending_a_preview_copy_kills_what_carries_its_execution_and_no_other()
    {
        if (!OperatingSystem.IsLinux()) return;
        Process Start(string execution)
        {
            var psi = new ProcessStartInfo("setsid");
            psi.ArgumentList.Add("sleep");
            psi.ArgumentList.Add("300");
            psi.Environment[ProcessMark.PreviewCopyVariable] = execution;
            return Process.Start(psi)!;
        }
        var execution = Guid.NewGuid().ToString("N");
        using var copy = Start(execution);
        using var other = Start(Guid.NewGuid().ToString("N"));

        try
        {
            await RunAsync("sh", ExecRunHost.KillPreviewCopyScript, execution);

            await copy.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);
            Assert.False(other.HasExited);
        }
        finally
        {
            if (!copy.HasExited) copy.Kill();
            other.Kill();
        }
    }

    [Fact]
    public async Task Killing_a_marked_command_that_has_exited_ends_what_it_left_in_a_process_group_of_its_own()
    {
        if (!OperatingSystem.IsLinux()) return;
        const string command = "run/command-1";
        var psi = new ProcessStartInfo("setsid");
        psi.ArgumentList.Add("sleep");
        psi.ArgumentList.Add("300");
        psi.Environment[ProcessMark.Variable] = command;
        using var left = Process.Start(psi)!;

        try
        {
            await RunAsync("sh", ExecRunHost.KillCommandScript, command, "marked");

            await left.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);
        }
        finally
        {
            if (!left.HasExited) left.Kill();
        }
    }

    [Fact]
    public async Task A_marked_command_killed_while_it_is_still_setting_up_starts_nothing()
    {
        if (!OperatingSystem.IsLinux()) return;

        await RunAsync("sh", ExecRunHost.KillCommandScript, "run/command-1", "marked");
        await RunAsync("sh", ExecRunHost.CommandWrapper, _directory, "run/command-1", "", "", "touch", "started");
        Assert.False(File.Exists(Path.Combine(_directory, "started")));

        await RunAsync("sh", ExecRunHost.CommandWrapper, _directory, "run/command-2", "", "", "touch", "started");
        Assert.True(File.Exists(Path.Combine(_directory, "started")));
    }

    [Theory]
    [InlineData("setsid")]
    [InlineData("sh")]
    public async Task A_terminal_ended_while_it_is_still_setting_up_starts_nothing(string starter)
    {
        if (!OperatingSystem.IsLinux()) return;

        await RunAsync("sh", ExecRunHost.EndTerminalScript, "run/terminal-1");
        await RunAsync(starter, ExecRunHost.TerminalWrapper, _directory, "", "", "run/terminal-1", "touch", "started");
        Assert.False(File.Exists(Path.Combine(_directory, "started")));

        await RunAsync(starter, ExecRunHost.TerminalWrapper, _directory, "", "", "run/terminal-2", "touch", "started");
        Assert.True(File.Exists(Path.Combine(_directory, "started")));
    }
}
