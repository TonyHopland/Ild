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
