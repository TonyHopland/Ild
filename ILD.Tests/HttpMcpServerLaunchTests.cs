using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Tests.Fakes;

namespace ILD.Tests;

/// <summary>A custom MCP server with an address reaches each CLI in that CLI's own format, without its header values on the command line or in the log.</summary>
[SupportedOSPlatform("linux")]
public sealed class HttpMcpServerLaunchTests : IDisposable
{
    private const string Secret = "header-secret-value";
    private const string Url = "https://mcp.example.com/mcp";

    private readonly string _dir = Directory.CreateTempSubdirectory("ild-http-mcp-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    [Theory]
    [InlineData("claude-code", $$$"""{"type":"http","url":"{{{Url}}}","headers":{"Authorization":"{{{Secret}}}"}}""")]
    [InlineData("copilot", $$$"""{"type":"http","url":"{{{Url}}}","headers":{"Authorization":"{{{Secret}}}"},"tools":["*"]}""")]
    [InlineData("agy", $$$"""{"serverUrl":"{{{Url}}}","headers":{"Authorization":"{{{Secret}}}"}}""")]
    [InlineData("opencode", $$$"""{"type":"remote","url":"{{{Url}}}","headers":{"Authorization":"{{{Secret}}}"}}""")]
    [InlineData("pi", $$$"""{"url":"{{{Url}}}","headers":{"Authorization":"{{{Secret}}}"},"exposure":"direct"}""")]
    [InlineData("codex", $$$"""{url="{{{Url}}}",env_http_headers={"Authorization"="ILD_MCP_HEADER_0_0"}}""")]
    public async Task A_server_with_an_address_reaches_the_launch_and_its_header_values_stay_off_the_command_line(string type, string expected)
    {
        var environment = new TestProcessEnvironment { { "HOME", _dir } };
        var (adapter, log) = Adapter(type, environment);
        var servers = $$"""{"docs":{"url":"{{Url}}","headers":{"Authorization":"{{Secret}}"} } }""";
        var provider = new AiProvider
        {
            Id = Guid.NewGuid(),
            Name = "p",
            Type = type,
            BaseUrl = string.Empty,
            Model = "model",
            Config = JsonSerializer.Serialize(new { binaryPath = WriteRecordingCli(), customMcpServersJson = servers }),
        };

        await adapter.ExecuteAsync(new AgentExecutionContext(
            Provider: provider,
            Prompt: "go",
            RunContext: new LoopRunContext(Guid.NewGuid(), "wi", "t", "d", _dir, "main", new List<string>(), null),
            ExecutionCount: 1,
            Cancel: TestContext.Current.CancellationToken));

        var argv = File.ReadAllText(Path.Combine(_dir, "argv"));
        var env = File.ReadAllLines(Path.Combine(_dir, "env"));
        var config = File.ReadAllText(Path.Combine(_dir, "config"));
        switch (type)
        {
            case "codex":
                Assert.Contains($"mcp_servers.docs={expected}", argv.Split('\0'));
                Assert.Contains($"ILD_MCP_HEADER_0_0={Secret}", env);
                break;
            case "pi":
                Assert.Contains($"""["docs",{expected}]""", config);
                // The extension holds the header values, so it goes when the launch does.
                var arguments = argv.Split('\0');
                Assert.False(File.Exists(arguments[Array.IndexOf(arguments, "-e") + 1]));
                break;
            case "opencode":
                var content = env.Single(line => line.StartsWith("OPENCODE_CONFIG_CONTENT=", StringComparison.Ordinal)).Split('=', 2)[1];
                AssertJson(expected, JsonNode.Parse(content)!["mcp"]!["docs"]);
                break;
            default:
                AssertJson(expected, JsonNode.Parse(config)!["mcpServers"]!["docs"]);
                break;
        }

        Assert.DoesNotContain(Secret, argv);
        Assert.All(log.Entries, entry => Assert.DoesNotContain(Secret, entry.Text + entry.Exception));
    }

    private static (IAgentAdapter, RecordingLogger) Adapter(string type, IProcessEnvironment environment)
    {
        static (IAgentAdapter, RecordingLogger) With<T>(Func<RecordingLogger<T>, IAgentAdapter> create)
        {
            var log = new RecordingLogger<T>();
            return (create(log), log);
        }

        return type switch
        {
            "claude-code" => With<ClaudeCodeAdapter>(log => new ClaudeCodeAdapter(log, environment)),
            "copilot" => With<CopilotAdapter>(log => new CopilotAdapter(log, environment)),
            "agy" => With<AgyAdapter>(log => new AgyAdapter(log, environment)),
            "opencode" => With<OpenCodeAdapter>(log => new OpenCodeAdapter(log, environment)),
            "codex" => With<CodexAdapter>(log => new CodexAdapter(log, environment)),
            _ => With<PiAdapter>(log => new PiAdapter(environment, log)),
        };
    }

    private static void AssertJson(string expected, JsonNode? actual)
        => Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), actual?.ToJsonString());

    /// <summary>A stand-in CLI that records its arguments, its environment and the MCP config it was handed.</summary>
    private string WriteRecordingCli()
    {
        var script = Path.Combine(_dir, "cli.sh");
        File.WriteAllText(script,
            "#!/bin/sh\n" +
            $"printf '%s\\0' \"$@\" > '{_dir}/argv'\n" +
            $"env > '{_dir}/env'\n" +
            $"for a in \"$@\" '@{_dir}/.gemini/config/mcp_config.json'; do f=\"${{a#@}}\"; [ ! -f \"$f\" ] || cat \"$f\"; done > '{_dir}/config'\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }
}
