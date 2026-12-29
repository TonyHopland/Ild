using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using ILD.Tests.Fakes;

namespace ILD.Tests;

/// <summary>
/// What an MCP client sees of the real <c>ild-mcp-server.dll</c> over stdio: the
/// handshake, the tool list with each tool's input schema (pinned in
/// <c>Fixtures/mcp-tool-input-schemas.json</c>, captured from the server), and
/// the content a tools/call returns for an answer and for a refusal from the
/// ILD API, which a loopback stand-in plays here. Which protocol versions it
/// negotiates is the MCP SDK's, so it is not pinned here.
/// </summary>
public sealed class McpServerStdioCompatibilityTests : IDisposable
{
    private const string GuideBody = "Loop authoring guide: nodes, edges and rules.";
    private const string RefusalBody = """{"error":"Unauthorized","message":"Invalid or expired session"}""";

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(120);

    private readonly CancellationTokenSource _cts = new(Guard);
    private readonly TcpListener _api = new(IPAddress.Loopback, 0);
    private readonly StringBuilder _stderr = new();
    private Process? _server;
    private int _nextId;
    private string? _instructions;

    public McpServerStdioCompatibilityTests()
    {
        _api.Start();
        _ = ServeApiAsync(_cts.Token);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _api.Stop();
        if (_server is not null)
        {
            try { _server.Kill(entireProcessTree: true); } catch { /* already gone */ }
            _server.Dispose();
        }
        _cts.Dispose();
    }

    [Fact]
    public async Task A_client_gets_the_pinned_tools_and_the_apis_answers_and_refusals()
    {
        const string protocolVersion = "2025-11-25";
        var ct = _cts.Token;
        StartServer(psi => psi.Environment["ILD_LOOP_RUN_ID"] = Guid.NewGuid().ToString());

        var init = await RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = protocolVersion,
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "ild-tests", ["version"] = "1.0.0" },
        }, ct);
        Assert.Equal(protocolVersion, (string?)init["protocolVersion"]);
        Assert.NotNull(init["capabilities"]?["tools"]);
        await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }, ct);

        var tools = await ListToolsAsync(ct);
        Assert.Equal(
            ILD.McpServer.ExternalAgentTools.RunToolTypes.SelectMany(t => McpToolInvoker.Names(t)).OrderBy(n => n, StringComparer.Ordinal),
            tools.Keys.OrderBy(n => n, StringComparer.Ordinal));

        var expected = JsonNode.Parse(RepositoryFiles.ReadAllText(
            Path.Combine("ILD.Tests", "Fixtures", "mcp-tool-input-schemas.json")))!.AsObject();
        Assert.Equal(
            expected.Select(p => p.Key).OrderBy(n => n, StringComparer.Ordinal),
            tools.Keys.OrderBy(n => n, StringComparer.Ordinal));
        foreach (var (name, schema) in expected)
        {
            Assert.True(
                JsonNode.DeepEquals(schema, tools[name]["inputSchema"]),
                $"{name}: input schema changed.\nexpected: {schema?.ToJsonString()}\nactual:   {tools[name]["inputSchema"]?.ToJsonString()}");
        }

        var answer = await RequestAsync("tools/call", new JsonObject
        {
            ["name"] = "get_loop_authoring_guide",
            ["arguments"] = new JsonObject(),
        }, ct);
        Assert.NotEqual(true, (bool?)answer["isError"]);
        var answerText = Assert.Single(answer["content"]!.AsArray())!;
        Assert.Equal("text", (string?)answerText["type"]);
        Assert.Equal(GuideBody, (string?)answerText["text"]);

        var refusal = await RequestAsync("tools/call", new JsonObject
        {
            ["name"] = "get_current_loop",
            ["arguments"] = new JsonObject(),
        }, ct);
        Assert.Equal(true, (bool?)refusal["isError"]);
        var refusalText = (string?)Assert.Single(refusal["content"]!.AsArray())!["text"];
        Assert.Contains("401", refusalText);
        Assert.Contains("Invalid or expired session", refusalText);
        Assert.Contains($"{ApiUrl}/api/v1/agent/current-loop", refusalText);
    }

    [Theory]
    [InlineData("chat", "create,edit,manage,follow", "create_workitem,update_workitem,comment_on_issue,set_global_variable,change_loop_template,start_workitem,merge_pull_request,human_feedback_input,follow_workitem,get_permissions,get_ild_documentation", "")]
    [InlineData("chat", null, "get_permissions,list_requests,get_request,withdraw_request,withdraw_pr_write,list_workitems,set_global_variable,change_loop_template", "create_workitem,update_workitem,comment_on_issue,start_workitem,merge_pull_request,human_feedback_input,follow_workitem")]
    [InlineData("chat", "manage", "start_workitem,stop_run,merge_pull_request,human_feedback_input,pull_branch,start_preview,withdraw_pr_write,get_permissions", "create_workitem,update_workitem,follow_workitem")]
    [InlineData("chat", "create,edit", "create_workitem,update_workitem,add_workitem_dependency,get_permissions", "start_workitem,merge_pull_request,human_feedback_input,pull_branch,follow_workitem")]
    [InlineData("none", "create,edit,manage,follow", "get_permissions", "create_workitem,start_workitem,follow_workitem")]
    [InlineData("run", null, "create_workitem,update_workitem,comment_on_issue,set_global_variable,change_loop_template,human_feedback_input,human_feedback_edge,get_permissions", "start_workitem,merge_pull_request,follow_workitem,get_ild_documentation")]
    public async Task A_tool_is_listed_to_a_chat_only_while_the_permission_that_decides_it_is_not_off_and_to_a_run_always(
        string caller, string? groups, string listed, string notListed)
    {
        var ct = _cts.Token;
        StartServer(psi =>
        {
            if (caller == "chat") psi.Environment["ILD_CHAT_SESSION_ID"] = Guid.NewGuid().ToString();
            if (caller == "run") psi.Environment["ILD_LOOP_RUN_ID"] = Guid.NewGuid().ToString();
            if (groups is not null) psi.Environment["ILD_TOOL_GROUPS"] = groups;
        });
        await RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-06-18",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "ild-tests", ["version"] = "1.0.0" },
        }, ct);
        await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }, ct);

        var names = (await ListToolsAsync(ct)).Keys.ToHashSet(StringComparer.Ordinal);

        Assert.True(names.IsSupersetOf(listed.Split(',')), $"listed: {string.Join(',', names)}");
        Assert.Empty(names.Intersect(notListed.Split(',', StringSplitOptions.RemoveEmptyEntries)));
        Assert.DoesNotContain(names, ILD.McpServer.ExternalAgentTools.GrantOnlyToolNames.Contains);
        Assert.DoesNotContain(names, n => n.StartsWith("propose_", StringComparison.Ordinal));
        if (caller != "run")
            Assert.DoesNotContain(names, ILD.McpServer.ExternalAgentTools.RunOnlyToolNames.Contains);
    }

    [Fact]
    public async Task A_tool_is_listed_with_the_operators_instructions_the_api_serves()
    {
        var ct = _cts.Token;
        _instructions = """{"createWorkItem":"Name a branch.","updateWorkItem":null,"comment":null}""";
        StartServer(psi => psi.Environment["ILD_LOOP_RUN_ID"] = Guid.NewGuid().ToString());
        await RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-06-18",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "ild-tests", ["version"] = "1.0.0" },
        }, ct);
        await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }, ct);

        var tools = await ListToolsAsync(ct);

        Assert.EndsWith("Name a branch.", (string?)tools["create_workitem"]["description"]);
    }

    [Fact]
    public async Task A_server_handed_a_settings_file_calls_the_api_the_file_names()
    {
        var ct = _cts.Token;
        var file = Path.Combine(Path.GetTempPath(), $"ild-mcp-env-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, new JsonObject { ["ILD_API_URL"] = ApiUrl }.ToJsonString());
        try
        {
            StartServer(psi =>
            {
                psi.Environment["ILD_API_URL"] = "http://127.0.0.1:9";
                psi.Environment["ILD_MCP_ENV_FILE"] = file;
            });

            Assert.Equal(GuideBody, await InitializeAndReadGuideAsync(ct));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task A_server_handed_an_unusable_settings_file_keeps_stdout_for_mcp_and_uses_its_environment()
    {
        var ct = _cts.Token;
        var file = Path.Combine(Path.GetTempPath(), $"ild-mcp-env-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, "[1]");
        try
        {
            StartServer(psi => psi.Environment["ILD_MCP_ENV_FILE"] = file);

            Assert.Equal(GuideBody, await InitializeAndReadGuideAsync(ct));
        }
        finally
        {
            File.Delete(file);
        }
    }

    private async Task<string?> InitializeAndReadGuideAsync(CancellationToken ct)
    {
        await RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-06-18",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "ild-tests", ["version"] = "1.0.0" },
        }, ct);
        await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }, ct);
        var answer = await RequestAsync("tools/call", new JsonObject
        {
            ["name"] = "get_loop_authoring_guide",
            ["arguments"] = new JsonObject(),
        }, ct);
        Assert.NotEqual(true, (bool?)answer["isError"]);
        return (string?)Assert.Single(answer["content"]!.AsArray())!["text"];
    }

    private string ApiUrl => $"http://127.0.0.1:{((IPEndPoint)_api.LocalEndpoint).Port}";

    private void StartServer(Action<ProcessStartInfo>? configure = null)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(McpServerBinary.RunnableServerDll);
        foreach (var name in psi.Environment.Keys.ToArray())
        {
            if (name.StartsWith("ILD_", StringComparison.Ordinal)
                || name.EndsWith("_PROXY", StringComparison.OrdinalIgnoreCase))
                psi.Environment.Remove(name);
        }
        psi.Environment["ILD_API_URL"] = ApiUrl;
        configure?.Invoke(psi);

        _server = Process.Start(psi) ?? throw new InvalidOperationException("could not start dotnet");
        _server.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (_stderr) _stderr.AppendLine(e.Data);
        };
        _server.BeginErrorReadLine();
    }

    private async Task<Dictionary<string, JsonObject>> ListToolsAsync(CancellationToken ct)
    {
        var tools = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var parameters = new JsonObject();
            if (cursor is not null) parameters["cursor"] = cursor;
            var page = await RequestAsync("tools/list", parameters, ct);
            foreach (var tool in page["tools"]!.AsArray())
                tools.Add((string)tool!["name"]!, tool.AsObject());
            cursor = (string?)page["nextCursor"];
        }
        while (cursor is not null);
        return tools;
    }

    private async Task<JsonObject> RequestAsync(string method, JsonObject parameters, CancellationToken ct)
    {
        var message = await ExchangeAsync(method, parameters, ct);
        Assert.True(message["error"] is null, $"{method} failed: {message["error"]?.ToJsonString()}");
        return message["result"]!.AsObject();
    }

    private async Task<JsonObject> ExchangeAsync(string method, JsonObject parameters, CancellationToken ct)
    {
        var id = ++_nextId;
        await SendAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters,
        }, ct);

        while (true)
        {
            var line = await _server!.StandardOutput.ReadLineAsync(ct);
            Assert.True(line is not null, $"the server closed stdout before answering {method}.\nstderr:\n{Stderr()}");
            if (string.IsNullOrWhiteSpace(line)) continue;

            var message = JsonNode.Parse(line)!.AsObject();
            if (message["id"] is null || message["method"] is not null || (int)message["id"]! != id)
                continue;

            return message;
        }
    }

    private async Task SendAsync(JsonObject message, CancellationToken ct)
    {
        var stdin = _server!.StandardInput.BaseStream;
        await stdin.WriteAsync(Encoding.UTF8.GetBytes(message.ToJsonString() + "\n"), ct);
        await stdin.FlushAsync(ct);
    }

    private string Stderr()
    {
        lock (_stderr) return _stderr.ToString();
    }

    private async Task ServeApiAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var connection = await _api.AcceptTcpClientAsync(ct);
                _ = AnswerAsync(connection, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
    }

    private async Task AnswerAsync(TcpClient connection, CancellationToken ct)
    {
        using (connection)
        {
            try
            {
                var stream = connection.GetStream();
                var head = new StringBuilder();
                var buffer = new byte[4096];
                while (!head.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    var read = await stream.ReadAsync(buffer, ct);
                    if (read == 0) return;
                    head.Append(Encoding.ASCII.GetString(buffer, 0, read));
                }

                var requestLine = head.ToString().Split("\r\n")[0].Split(' ');
                var (status, body) = (requestLine[0], requestLine[1]) switch
                {
                    ("GET", "/api/v1/agent/loop-authoring-guide") => ("200 OK", GuideBody),
                    ("GET", "/api/v1/agent/instructions") when _instructions is not null => ("200 OK", _instructions),
                    _ => ("401 Unauthorized", RefusalBody),
                };

                var payload = Encoding.UTF8.GetBytes(body);
                var response = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 {status}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(response, ct);
                await stream.WriteAsync(payload, ct);
                await stream.FlushAsync(ct);
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
        }
    }
}
