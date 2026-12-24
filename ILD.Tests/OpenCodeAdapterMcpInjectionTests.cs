using ILD.Core.Services.Implementations.Adapters;
using ILD.Data.DTOs;
using ILD.Data.Entities;

namespace ILD.Tests;

/// <summary>
/// Verifies that the OpenCodeAdapter advertises the ILD MCP server in the
/// generated opencode config so spawned agents can call list/create tools
/// against the agent-scoped API.
///
/// The adapter writes the config via <c>OPENCODE_CONFIG_CONTENT</c>; the
/// child opencode process never reads the user's <c>~/.config/opencode</c>,
/// so we have to inject the entry ourselves.
/// </summary>
public class OpenCodeAdapterMcpInjectionTests : IDisposable
{
    private readonly string _tempDir;
    private readonly TestProcessEnvironment _environment;

    public OpenCodeAdapterMcpInjectionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "ild-mcp-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        var fakeDll = Path.Combine(_tempDir, "ild-mcp-server.dll");
        File.WriteAllText(fakeDll, "");

        _environment = new TestProcessEnvironment
        {
            { "ILD_MCP_SERVER_DLL", fakeDll },
            { "ILD_API_URL", "http://api.invalid:1234" },
            { "ILD_API_TOKEN", "test-token" },
        };
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best effort */ }
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void ResolveIldMcpServerDll_returns_override()
    {
        var resolved = IldMcpServer.ResolveServerDll(_environment);
        Assert.NotNull(resolved);
        Assert.True(File.Exists(resolved));
    }

    [Fact]
    public void BuildIldMcpEntry_includes_run_id_and_api_credentials()
    {
        var runId = Guid.NewGuid();
        var ctx = new LoopRunContext(
            LoopRunId: runId,
            WorkItemId: Guid.NewGuid().ToString(),
            WorkItemTitle: "t",
            WorkItemDescription: "d",
            WorktreePath: "/tmp",
            BranchName: "main",
            EventLogSummary: new List<string>(),
            PreviousNodeOutput: null);

        var entry = OpenCodeAdapter.BuildIldMcpEntry(ctx, environment: _environment);
        Assert.NotNull(entry);

        Assert.Equal("local", entry!["type"]);

        var command = (string[])entry["command"]!;
        Assert.Equal("dotnet", command[0]);
        Assert.EndsWith("ild-mcp-server.dll", command[1]);

        var env = (Dictionary<string, object?>)entry["environment"]!;
        Assert.Equal("http://api.invalid:1234", env["ILD_API_URL"]);
        Assert.Equal("test-token", env["ILD_API_TOKEN"]);
        Assert.Equal(runId.ToString(), env["ILD_LOOP_RUN_ID"]);
        Assert.Equal(330_000, entry["timeout"]);
    }

    [Fact]
    public void BuildIldMcpEntry_without_a_run_context_is_a_local_entry_carrying_no_run_id()
    {
        _environment.Set("ILD_MCP_SERVER_DLL", "/nonexistent/path/ild-mcp-server.dll");

        var entry = OpenCodeAdapter.BuildIldMcpEntry(runContext: null, environment: _environment);

        Assert.NotNull(entry);
        Assert.Equal("local", entry["type"]);
        var env = (Dictionary<string, object?>)entry["environment"]!;
        Assert.False(env.ContainsKey("ILD_LOOP_RUN_ID"));
    }
}
