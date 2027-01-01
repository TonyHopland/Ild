using System.Net.WebSockets;
using ILD.Api.Services;
using ILD.Core.Services.Implementations.CliConfigure;
using ILD.Core.Services.Implementations.Files;
using ILD.Core.Services.Implementations.ModelGateway;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Isolated;
using ILD.Core.Services.RunHosts.Local;
using ILD.Data.Entities;
using ILD.Tests.Fakes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ILD.Tests;

/// <summary>A terminal opened to change settings, from the CLI's start to the held review.</summary>
public sealed class CliConfigureSessionTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("ild-cli-session");

    public void Dispose() => _root.Delete(recursive: true);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_CLI_gets_none_of_ILDs_secrets_and_leaves_no_home_and_no_secret_in_the_log()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("The stand-in CLI is a shell script.");
        const string secret = "s3cr3t-value";
        // A name on the list of ILD's own secrets that no other test reads from the environment.
        const string ildSecret = "WORKITEM_API_KEYS";
        var cli = Path.Combine(_root.FullName, "cli");
        var script = """
            #!/bin/sh
            printf '{"model":"%s","hooks":{}}' "$HOME|${ILDSECRET:-unset}" > "$HOME/.claude/settings.json"
            printf '{"mcpServers":{"mine":{"command":"npx","env":{"TOKEN":"SECRET"}}}}' > "$HOME/.claude.json"
            echo SECRET
            """.Replace("ILDSECRET", ildSecret).Replace("\"SECRET\"", "\"" + secret + "\"").Replace("echo SECRET", "echo " + secret);
        await File.WriteAllTextAsync(cli, script.ReplaceLineEndings("\n"), Ct);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(cli, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var registry = new Mock<IAgentAdapterRegistry>();
        registry.Setup(r => r.ResolveForProvider(It.IsAny<AiProvider>())).Returns(() => new Mock<IAgentAdapter>().Object);
        var log = new RecordingLogger<CliConfigureService>();
        var reviews = new CliReviewStore();
        var host = new LocalRunHost();
        var service = new CliConfigureService(
            log, registry.Object, reviews, host, RunHostSelection.For(host),
            new Mock<IModelGatewayRegistry>().Object, new Mock<IHttpClientFactory>().Object);
        var provider = new AiProvider
        {
            Id = Guid.NewGuid(),
            Name = "Claude",
            Type = "claude-code",
            Config = System.Text.Json.JsonSerializer.Serialize(new { binaryPath = cli }),
        };
        var target = new CliTarget(false, provider.Id);
        var (server, client) = WebSocketPair.Create();

        var before = Environment.GetEnvironmentVariable(ildSecret);
        Environment.SetEnvironmentVariable(ildSecret, "of-ild");
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            limit.CancelAfter(TestLimits.Wait);
            var running = service.RunAsync(server, target, provider, 80, 24, limit.Token);
            var buffer = new byte[4096];
            while ((await client.ReceiveAsync(new ArraySegment<byte>(buffer), limit.Token)).MessageType != WebSocketMessageType.Close) { }
            await client.CloseAsync(WebSocketCloseStatus.NormalClosure, null, limit.Token);
            await running;
        }
        finally
        {
            Environment.SetEnvironmentVariable(ildSecret, before);
        }

        var changes = reviews.Get(target, out _)!.Changes!;
        var seen = changes.Patch["model"]!.ToString().Split('|');
        Assert.Equal("unset", seen[1]);
        Assert.False(Directory.Exists(seen[0]));
        Assert.Equal(secret, changes.Patch["mcpServers"]!["mine"]!["env"]!["TOKEN"]!.ToString());
        Assert.DoesNotContain(log.Entries, e => e.Text.Contains(secret, StringComparison.Ordinal) || e.Exception?.ToString().Contains(secret, StringComparison.Ordinal) == true);
    }

    [Theory]
    [InlineData(true, "isn't installed")]
    [InlineData(false, "stopped after the check")]
    public async Task Configuring_in_a_container_needs_a_version_of_ILDs_only_when_the_store_installs_it(bool fromStore, string refusal)
    {
        var adapter = new Mock<IAgentAdapter>();
        adapter.Setup(a => a.NotSignedInMessageAsync(It.IsAny<AiProvider>(), It.IsAny<CancellationToken>())).ReturnsAsync("stopped after the check");
        var registry = new Mock<IAgentAdapterRegistry>();
        registry.Setup(r => r.ResolveForProvider(It.IsAny<AiProvider>())).Returns(() => adapter.Object);
        var signIn = new Mock<ISignInTerminalHost>();
        signIn.SetupGet(s => s.AgentsFromStore).Returns(fromStore);
        var host = new LocalRunHost();
        var service = new CliConfigureService(
            new RecordingLogger<CliConfigureService>(), registry.Object, new CliReviewStore(), host,
            new RunHostSelection(host, host, null, signIn.Object, null), new Mock<IModelGatewayRegistry>().Object, new Mock<IHttpClientFactory>().Object);
        var provider = new AiProvider { Id = Guid.NewGuid(), Name = "Copilot", Type = "copilot", Config = "{}" };
        var (server, client) = WebSocketPair.Create();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TestLimits.Wait);

        var running = service.RunAsync(server, new CliTarget(false, provider.Id), provider, 80, 24, limit.Token);
        var text = new System.Text.StringBuilder();
        var buffer = new byte[4096];
        WebSocketReceiveResult received;
        do
        {
            received = await client.ReceiveAsync(new ArraySegment<byte>(buffer), limit.Token);
            text.Append(System.Text.Encoding.UTF8.GetString(buffer, 0, received.Count));
        }
        while (received.MessageType != WebSocketMessageType.Close);
        await client.CloseAsync(WebSocketCloseStatus.NormalClosure, null, limit.Token);
        await running;

        Assert.Contains(refusal, text.ToString() + received.CloseStatusDescription);
    }

    [Fact]
    public async Task A_last_read_that_takes_too_long_keeps_the_one_before_it()
    {
        var provider = new AiProvider { Id = Guid.NewGuid(), Name = "Claude", Type = "claude-code", Settings = """{"model":"sonnet"}""" };
        var launch = CliConfigureLaunch.Build(new CliLaunchRequest(
            provider, "/tmp/home", null, null, null, [], new Dictionary<string, string>(), []), new Mock<IAgentAdapter>().Object);
        var watch = new CliConfigureService.Watch(launch);
        var first = new HomeSnapshot(new Dictionary<string, string>(), [], []);
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = false;

        await watch.WhileAsync(
            (_, _, _) =>
            {
                if (Volatile.Read(ref closed)) throw new OperationCanceledException();
                read.TrySetResult();
                return Task.FromResult(first);
            },
            async () =>
            {
                await read.Task.WaitAsync(TestLimits.Wait, Ct);
                Volatile.Write(ref closed, true);
            },
            TimeSpan.FromMilliseconds(10), NullLogger.Instance);

        Assert.Same(first, watch.Result);
    }

    [Fact]
    public async Task The_container_writes_a_read_only_login_into_a_folder_that_is_not_there_yet()
    {
        if (OperatingSystem.IsWindows() || !OperatingSystem.IsLinux()) Assert.Skip("The script runs in a Linux container.");
        var file = Path.Combine(_root.FullName, ".config", "antigravity", "login");

        var start = new System.Diagnostics.ProcessStartInfo("/bin/sh") { RedirectStandardInput = true };
        foreach (var argument in new[] { "-c", ExecRunHost.WriteSignInFileScript(readOnly: true), "sh", file })
            start.ArgumentList.Add(argument);
        using var process = System.Diagnostics.Process.Start(start)!;
        await process.StandardInput.WriteAsync("token");
        process.StandardInput.Close();
        await process.WaitForExitAsync(Ct);

        Assert.Equal(0, process.ExitCode);
        Assert.Equal("token", await File.ReadAllTextAsync(file, Ct));
        if (OperatingSystem.IsWindows()) return;
        Assert.Equal(UnixFileMode.UserRead, File.GetUnixFileMode(file));
        // A test running as root could write there whatever the mode says.
        Assert.True(File.GetUnixFileMode(Path.GetDirectoryName(file)!).HasFlag(UnixFileMode.UserWrite));
    }

    [Fact]
    public async Task The_container_reads_no_link_oversized_or_unreadable_file()
    {
        if (OperatingSystem.IsWindows() || !OperatingSystem.IsLinux()) Assert.Skip("The script runs in a Linux container.");
        var home = _root.CreateSubdirectory("home").FullName;
        var bin = _root.CreateSubdirectory("bin").FullName;
        await File.WriteAllTextAsync(Path.Combine(home, "ok"), "text", Ct);
        await File.WriteAllTextAsync(Path.Combine(home, "big"), new string('x', 11), Ct);
        await File.WriteAllTextAsync(Path.Combine(home, "denied"), "deny", Ct);
        File.CreateSymbolicLink(Path.Combine(home, "link"), Path.Combine(home, "ok"));
        // Stands in for a read that fails, which a test running as root cannot get from permissions.
        var base64 = Path.Combine(bin, "base64");
        await File.WriteAllTextAsync(base64, "#!/bin/sh\ntext=$(cat)\n[ \"$text\" != deny ] || exit 1\nprintf %s \"$text\" | PATH=/usr/bin:/bin base64 \"$@\"\n", Ct);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(base64, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var start = new System.Diagnostics.ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true };
        foreach (var argument in new[] { "-c", ExecRunHost.SnapshotScript, "sh", home, "10", "ok", "big", "denied", "link", "gone", "--" })
            start.ArgumentList.Add(argument);
        start.Environment["PATH"] = $"{bin}:/usr/bin:/bin";
        using var process = System.Diagnostics.Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct);

        Assert.Equal(["F ok dGV4dA==", "U big", "U denied", "U link"], output.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }
}
