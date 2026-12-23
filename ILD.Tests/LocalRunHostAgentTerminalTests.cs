using System.Diagnostics;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Local;
using ILD.Data.Enums;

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

    [Fact]
    public async Task Ending_a_terminal_ends_what_the_CLI_started_in_a_session_of_its_own()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "needs Linux with setsid");
        var ct = TestContext.Current.CancellationToken;
        var pidFile = Path.Combine(_dir, "child.pid");
        var psi = new ProcessStartInfo("/bin/sh") { WorkingDirectory = _dir };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("setsid sleep 300 < /dev/null > /dev/null 2>&1 & echo $! > child.pid.part && mv child.pid.part child.pid; wait");
        var terminal = await LocalRunHost.Shared.OpenAgentTerminalAsync(
            RunCommand.Agent(psi, Guid.NewGuid(), null, NetworkMode.Monitor, null), 80, 24, ct);
        await EgressProxyTests.WaitUntilAsync(() => File.Exists(pidFile));
        var child = int.Parse(await File.ReadAllTextAsync(pidFile, ct));

        await terminal.EndAsync();

        await EgressProxyTests.WaitUntilAsync(() => !Alive(child));
        terminal.Pty.Dispose();
    }
}
