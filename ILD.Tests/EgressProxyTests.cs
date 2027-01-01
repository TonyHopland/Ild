using System.Net;
using System.Net.Sockets;
using System.Text;
using ILD.Core.Services.Implementations.ModelGateway;
using ILD.Core.Services.Implementations.Network;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Container;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Migrations;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace ILD.Tests;

/// <summary>
/// The egress proxy end to end over loopback: a real listener, a real upstream,
/// and the real database-backed policy, so "an edit changes the outcome of the
/// agent's next connection without a restart" is shown rather than asserted
/// about a fake.
/// </summary>
public sealed class EgressProxyTests : IAsyncLifetime
{
    private readonly TestDb _db = new();
    private readonly RecordingLog _log = new();
    private readonly ServiceProvider _services;
    private readonly EgressPolicy _policy;
    private readonly FakeClock _clock = new();
    private EgressProxy? _proxy;
    private int _proxyPort;
    private TcpListener? _upstream;
    private int _upstreamPort;
    private readonly List<ScriptedUpstream> _scripted = new();
    private readonly List<EgressProxy> _extraProxies = new();

    public EgressProxyTests()
    {
        // A connection per scope: the proxy reads on its own threads, and neither
        // a DbContext nor a SQLite connection may be shared across them.
        var services = new ServiceCollection();
        services.AddScoped(_ => _db.OnOwnConnection());
        services.AddScoped<INetworkPolicyStore, NetworkPolicyStore>();
        services.AddScoped<IAppSettingStore, AppSettingStore>();
        _services = services.BuildServiceProvider();
        _policy = new EgressPolicy(_services.GetRequiredService<IServiceScopeFactory>(), _clock);
    }

    public async ValueTask InitializeAsync()
    {
        _upstream = TcpListener.Create(0);
        _upstream.Start();
        _upstreamPort = ((IPEndPoint)_upstream.LocalEndpoint).Port;
        _ = ServeUpstreamAsync(_upstream);

        _proxy = new EgressProxy(new EgressProxyOptions(true, 0), Creds, _policy, _log, NullLogger<EgressProxy>.Instance, PublicResolve, DialUpstream);
        await _proxy.StartAsync(CancellationToken.None);
        _proxyPort = await _proxy.BoundPort.WaitAsync(TestLimits.Wait);
    }

    internal static readonly EgressCredentials Creds = new(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());

    /// <summary>The <c>Proxy-Authorization</c> header value a launch with <paramref name="scope"/> sends.</summary>
    internal static string Header(LaunchScope scope)
        => "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{EgressCredentials.User}:{Creds.Mint(scope)}"));

    /// <summary>A request head with the valid credential of a launch with no scope added after its request line.</summary>
    internal static string Authed(string head)
        => head.Contains("Proxy-Authorization", StringComparison.OrdinalIgnoreCase)
            ? head
            : head.Insert(head.IndexOf("\r\n", StringComparison.Ordinal) + 2, $"Proxy-Authorization: {Header(default)}\r\n");

    private static readonly IPAddress TestNet = IPAddress.Parse("203.0.113.9");

    /// <summary>An IP literal stands for itself, any name resolves to a public address: the listeners of these tests sit on loopback, which the proxy refuses, so the dial seam reaches them.</summary>
    private static Task<IPAddress[]> PublicResolve(string host, CancellationToken ct)
        => Task.FromResult(IPAddress.TryParse(host.Trim('[', ']'), out var literal) ? new[] { literal } : new[] { TestNet });

    private int _dials;

    private async Task<TcpClient> DialUpstream(IPAddress[] addresses, int port, CancellationToken ct)
    {
        Interlocked.Increment(ref _dials);
        var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync(IPAddress.Loopback, port, ct);
        return client;
    }

    public async ValueTask DisposeAsync()
    {
        if (_proxy is not null) await _proxy.StopAsync(CancellationToken.None);
        foreach (var extra in _extraProxies) await extra.StopAsync(CancellationToken.None);
        _upstream?.Stop();
        foreach (var scripted in _scripted) scripted.Dispose();
        await _services.DisposeAsync();
        _db.Dispose();
    }

    /// <summary>
    /// Echoes raw bytes on a tunnel, and answers any plain HTTP request with a
    /// small 200 so the same listener serves CONNECT and plain-HTTP tests.
    /// </summary>
    private static async Task ServeUpstreamAsync(TcpListener listener)
    {
        while (true)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(); }
            catch (Exception) { return; }
            _ = Task.Run(async () =>
            {
                using (client)
                {
                    var stream = client.GetStream();
                    var buffer = new byte[4096];
                    int read;
                    while ((read = await stream.ReadAsync(buffer)) > 0)
                    {
                        var text = Encoding.ASCII.GetString(buffer, 0, read);
                        if (text.StartsWith("GET ", StringComparison.Ordinal))
                        {
                            var body = "hello from upstream";
                            var reply = $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\nX-Saw: {text.Split("\r\n")[0]}\r\n\r\n{body}";
                            await stream.WriteAsync(Encoding.ASCII.GetBytes(reply));
                            return;
                        }
                        await stream.WriteAsync(buffer.AsMemory(0, read));
                    }
                }
            });
        }
    }

    private async Task SetModeAsync(NetworkMode mode)
    {
        await _db.Settings.UpsertAsync(AppSettingKeys.NetworkMode, EgressRules.ModeName(mode));
        _policy.Invalidate();
    }

    private async Task<NetworkPolicyEntry> ListAsync(string host, NetworkListKind kind, Guid? provider = null)
    {
        var entry = new NetworkPolicyEntry { Host = host, ListKind = kind, AiProviderId = provider };
        await _db.Network.AddEntryAsync(entry);
        _policy.Invalidate();
        return entry;
    }

    private async Task<(TcpClient Client, string StatusLine)> ConnectAsync(string host, Guid? provider = null, string? installer = null, LaunchScope? launch = null)
    {
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _proxyPort);
        var stream = client.GetStream();
        var auth = $"Proxy-Authorization: {Header(launch ?? new LaunchScope(Provider: provider, Installer: installer))}\r\n";
        var request = $"CONNECT {host}:{_upstreamPort} HTTP/1.1\r\nHost: {host}:{_upstreamPort}\r\n{auth}\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
        var status = await ReadLineAsync(stream);
        while ((await ReadLineAsync(stream)).Length > 0) { }
        return (client, status);
    }

    private static async Task<string> ReadLineAsync(NetworkStream stream)
    {
        var line = new StringBuilder();
        var one = new byte[1];
        using var cts = new CancellationTokenSource(TestLimits.Wait);
        while (await stream.ReadAsync(one, cts.Token) == 1)
        {
            if (one[0] == '\n') break;
            if (one[0] != '\r') line.Append((char)one[0]);
        }
        return line.ToString();
    }

    private static async Task<string> ReadToEndAsync(NetworkStream stream)
    {
        using var cts = new CancellationTokenSource(TestLimits.Wait);
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, cts.Token);
        return Encoding.ASCII.GetString(ms.ToArray());
    }

    private static async Task<string> EchoAsync(TcpClient client, string payload)
    {
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(payload));
        var buffer = new byte[payload.Length];
        var got = 0;
        using var cts = new CancellationTokenSource(TestLimits.Wait);
        while (got < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(got), cts.Token);
            if (n == 0) break;
            got += n;
        }
        return Encoding.ASCII.GetString(buffer, 0, got);
    }

    [Fact]
    public async Task Off_mode_relays_every_connect_and_records_it_as_advisory()
    {
        var (client, status) = await ConnectAsync("localhost");
        using (client)
        {
            Assert.StartsWith("HTTP/1.1 200", status);
            Assert.Equal("ping through the tunnel", await EchoAsync(client, "ping through the tunnel"));
        }

        var record = Assert.Single(_log.Entries);
        Assert.Equal(("localhost", _upstreamPort, NetworkDecision.Advisory, (Guid?)null), record);
    }

    [Fact]
    public async Task Blacklisting_a_host_denies_the_next_connection_without_a_restart()
    {
        await SetModeAsync(NetworkMode.Blacklist);

        var (first, before) = await ConnectAsync("localhost");
        Assert.StartsWith("HTTP/1.1 200", before);
        Assert.Equal("x", await EchoAsync(first, "x"));
        first.Dispose();
        await WaitUntilAsync(() => _proxy!.OpenTunnelCount == 0);

        await ListAsync("localhost", NetworkListKind.Blacklist);

        var (second, after) = await ConnectAsync("localhost");
        using (second)
        {
            Assert.StartsWith("HTTP/1.1 403", after);
            Assert.Contains("blocks localhost", await ReadToEndAsync(second.GetStream()));
        }

        Assert.Equal(
            new[] { NetworkDecision.Allowed, NetworkDecision.Blocked },
            _log.Entries.Select(e => e.Decision));
    }

    [Fact]
    public async Task A_host_blocked_while_its_connection_is_being_dialled_gets_no_tunnel()
    {
        await SetModeAsync(NetworkMode.Blacklist);
        var proxy = new EgressProxy(new EgressProxyOptions(true, 0), Creds, _policy, _log, NullLogger<EgressProxy>.Instance, PublicResolve,
            async (addresses, port, ct) =>
            {
                await ListAsync("localhost", NetworkListKind.Blacklist);
                return await DialUpstream(addresses, port, ct);
            });
        await proxy.StartAsync(TestContext.Current.CancellationToken);
        _extraProxies.Add(proxy);

        var (client, status) = await ConnectViaAsync(await proxy.BoundPort.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken), "localhost", _upstreamPort);

        using (client)
            Assert.DoesNotContain("200", status);
        await WaitUntilAsync(() => proxy.OpenTunnelCount == 0);
        Assert.Equal(new[] { NetworkDecision.Allowed, NetworkDecision.Blocked }, _log.Entries.Select(e => e.Decision));
    }

    [Fact]
    public async Task Whitelisting_a_host_allows_the_next_connection_without_a_restart()
    {
        // A provider's own host gets no special rule: the agent's direct call is judged like any other.
        var provider = Guid.NewGuid();
        await _db.Providers.CreateWithAgentAsync(new AiProvider { Id = provider, Name = "mine", Type = "claude-code", BaseUrl = "", Model = "" });

        var (monitored, monitoredStatus) = await ConnectAsync(GatewayRoutes.AnthropicHost, provider);
        monitored.Dispose();
        Assert.StartsWith("HTTP/1.1 200", monitoredStatus);
        await WaitUntilAsync(() => _proxy!.OpenTunnelCount == 0);

        await SetModeAsync(NetworkMode.Whitelist);

        var (first, before) = await ConnectAsync(GatewayRoutes.AnthropicHost, provider);
        first.Dispose();
        Assert.StartsWith("HTTP/1.1 403", before);

        await ListAsync(GatewayRoutes.AnthropicHost, NetworkListKind.Whitelist, provider);

        var (second, after) = await ConnectAsync(GatewayRoutes.AnthropicHost, provider);
        using (second)
        {
            Assert.StartsWith("HTTP/1.1 200", after);
            Assert.Equal("now allowed", await EchoAsync(second, "now allowed"));
        }

        Assert.Equal(
            new[] { NetworkDecision.Advisory, NetworkDecision.Blocked, NetworkDecision.Allowed },
            _log.Entries.Select(e => e.Decision));
    }

    [Fact]
    public async Task A_connection_is_logged_under_the_run_or_chat_its_credential_names_and_under_neither_for_other_launches()
    {
        var run = Guid.NewGuid();
        var chat = Guid.NewGuid();
        foreach (var scope in new[] { new LaunchScope(LaunchKind.Run, run), new LaunchScope(LaunchKind.Preview, run), new LaunchScope(LaunchKind.Chat, chat), new LaunchScope(LaunchKind.SignIn, run), new LaunchScope(LaunchKind.Installer, run, Installer: "agents") })
        {
            var (client, _) = await ConnectAsync("example.test", launch: scope);
            client.Dispose();
        }

        await WaitUntilAsync(() => _log.Entries.Count == 5);
        Assert.Equal(
            [new LogOwner(RunId: run), new LogOwner(RunId: run), new LogOwner(ChatSessionId: chat), default, default],
            _log.Owners);
    }

    [Fact]
    public async Task In_whitelist_mode_an_installer_reaches_the_hosts_allowed_for_it_and_no_others_and_is_logged_under_its_zone()
    {
        await _db.Network.AddEntryAsync(new NetworkPolicyEntry { Host = "registry.npmjs.org", ListKind = NetworkListKind.Whitelist, Installers = true }, TestContext.Current.CancellationToken);
        await SetModeAsync(NetworkMode.Whitelist);

        var (listed, listedStatus) = await ConnectAsync("registry.npmjs.org", installer: "repo-0123");
        using (listed)
            Assert.Equal("ping", await EchoAsync(listed, "ping"));
        var (unlisted, unlistedStatus) = await ConnectAsync("evil.example", installer: "repo-0123");
        unlisted.Dispose();
        // The installers' scope is theirs alone: an agent launch is judged by the global lists.
        var (agent, agentStatus) = await ConnectAsync("registry.npmjs.org");
        agent.Dispose();

        Assert.StartsWith("HTTP/1.1 200", listedStatus);
        Assert.StartsWith("HTTP/1.1 403", unlistedStatus);
        Assert.StartsWith("HTTP/1.1 403", agentStatus);
        Assert.Equal(
            [("registry.npmjs.org", NetworkDecision.Allowed, "repo-0123"), ("evil.example", NetworkDecision.Blocked, "repo-0123"), ("registry.npmjs.org", NetworkDecision.Blocked, null)],
            _log.Entries.Zip(_log.Installers, (e, i) => (e.Host, e.Decision, i)).ToArray());
    }

    [Fact]
    public async Task A_global_entry_also_admits_an_installer_and_an_installers_entry_blocks_in_blacklist_mode()
    {
        await SetModeAsync(NetworkMode.Whitelist);
        await ListAsync("global.example", NetworkListKind.Whitelist);
        var (global, globalStatus) = await ConnectAsync("global.example", installer: "agents");
        global.Dispose();
        Assert.StartsWith("HTTP/1.1 200", globalStatus);

        await SetModeAsync(NetworkMode.Blacklist);
        await _db.Network.AddEntryAsync(new NetworkPolicyEntry { Host = "bad.example", ListKind = NetworkListKind.Blacklist, Installers = true }, TestContext.Current.CancellationToken);
        _policy.Invalidate();
        var (installer, installerStatus) = await ConnectAsync("bad.example", installer: "toolchains");
        installer.Dispose();
        var (agent, agentStatus) = await ConnectAsync("bad.example");
        agent.Dispose();

        Assert.StartsWith("HTTP/1.1 403", installerStatus);
        Assert.StartsWith("HTTP/1.1 200", agentStatus);
    }

    [Fact]
    public async Task What_the_proxy_refused_an_installer_is_kept_for_the_length_of_its_install()
    {
        var refusals = new InstallerRefusals();
        var recorder = new NetworkLogRecorder(_services.GetRequiredService<IServiceScopeFactory>(), new Moq.Mock<INetworkNotifier>().Object, NullLogger<NetworkLogRecorder>.Instance, refusals);

        recorder.Record("early.example", 443, NetworkDecision.Blocked, null, installer: "agents");
        refusals.Begin("agents");
        recorder.Record("registry.example", 443, NetworkDecision.Blocked, null, installer: "agents");
        recorder.Record("registry.example", 443, NetworkDecision.Blocked, null, installer: "agents");
        recorder.Record("fine.example", 443, NetworkDecision.Allowed, null, installer: "agents");
        recorder.Record("other.example", 443, NetworkDecision.Blocked, null, installer: "toolchains");

        Assert.Equal(["registry.example:443"], refusals.Refused("agents"));
        refusals.End("agents");
        Assert.Empty(refusals.Refused("agents"));
    }

    [Fact]
    public async Task A_provider_scoped_whitelist_entry_admits_only_that_provider()
    {
        var mine = Guid.NewGuid();
        await _db.Providers.CreateWithAgentAsync(new AiProvider { Id = mine, Name = "mine", Type = "claude-code", BaseUrl = "", Model = "" });
        await SetModeAsync(NetworkMode.Whitelist);
        await ListAsync("localhost", NetworkListKind.Whitelist, mine);

        var (scoped, scopedStatus) = await ConnectAsync("localhost", mine);
        scoped.Dispose();
        var (other, otherStatus) = await ConnectAsync("localhost", Guid.NewGuid());
        other.Dispose();
        var (anonymous, anonymousStatus) = await ConnectAsync("localhost");
        anonymous.Dispose();

        Assert.StartsWith("HTTP/1.1 200", scopedStatus);
        Assert.StartsWith("HTTP/1.1 403", otherStatus);
        Assert.StartsWith("HTTP/1.1 403", anonymousStatus);
        Assert.Equal(mine, _log.Entries[0].Provider);
    }

    [Fact]
    public async Task Newly_blacklisting_a_host_resets_the_tunnel_already_open_to_it()
    {
        await SetModeAsync(NetworkMode.Blacklist);
        var (client, status) = await ConnectAsync("localhost");
        using (client)
        {
            Assert.StartsWith("HTTP/1.1 200", status);
            Assert.Equal("still open", await EchoAsync(client, "still open"));
            Assert.Equal(1, _proxy!.OpenTunnelCount);

            await ListAsync("localhost", NetworkListKind.Blacklist);

            // The proxy tears the relay down; the client sees end-of-stream (or a reset).
            var buffer = new byte[16];
            using var cts = new CancellationTokenSource(TestLimits.Wait);
            try
            {
                Assert.Equal(0, await client.GetStream().ReadAsync(buffer, cts.Token));
            }
            catch (IOException) { }
        }

        await WaitUntilAsync(() => _proxy!.OpenTunnelCount == 0);
        Assert.Contains(_log.Entries, e => e.Decision == NetworkDecision.Blocked && e.Host == "localhost");
    }

    /// <summary>
    /// The tunnel must be open to policy no later than the moment the client is
    /// told the CONNECT succeeded — otherwise a blacklist landing in between
    /// leaves a live relay the re-judging sweep never sees.
    /// </summary>
    [Fact]
    public async Task A_tunnel_is_visible_to_policy_as_soon_as_the_client_sees_the_connect_succeed()
    {
        await SetModeAsync(NetworkMode.Blacklist);
        var (client, status) = await ConnectAsync("localhost");
        using (client)
        {
            Assert.StartsWith("HTTP/1.1 200", status);
            Assert.Equal(1, _proxy!.OpenTunnelCount);

            // No traffic driven first, so the blacklist lands on a tunnel that
            // has never relayed a byte.
            await ListAsync("localhost", NetworkListKind.Blacklist);

            var buffer = new byte[16];
            using var cts = new CancellationTokenSource(TestLimits.Wait);
            try
            {
                Assert.Equal(0, await client.GetStream().ReadAsync(buffer, cts.Token));
            }
            catch (IOException) { }
        }

        await WaitUntilAsync(() => _proxy!.OpenTunnelCount == 0);
        Assert.Equal(
            new[] { NetworkDecision.Allowed, NetworkDecision.Blocked },
            _log.Entries.Select(e => e.Decision));
    }

    [Fact]
    public async Task A_plain_http_request_is_judged_by_its_host_and_forwarded_in_origin_form()
    {
        await SetModeAsync(NetworkMode.Whitelist);
        await ListAsync("localhost", NetworkListKind.Whitelist);

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _proxyPort, TestContext.Current.CancellationToken);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(Authed(
            $"GET http://localhost:{_upstreamPort}/things?x=1 HTTP/1.1\r\nHost: localhost:{_upstreamPort}\r\nProxy-Connection: keep-alive\r\n\r\n")), TestContext.Current.CancellationToken);
        var response = await ReadToEndAsync(stream);

        Assert.StartsWith("HTTP/1.1 200", response);
        Assert.Contains("X-Saw: GET /things?x=1 HTTP/1.1", response);
        Assert.EndsWith("hello from upstream", response);
        Assert.Equal(("localhost", _upstreamPort, NetworkDecision.Allowed, (Guid?)null), Assert.Single(_log.Entries));
    }

    [Fact]
    public async Task An_allowed_connection_that_cannot_be_logged_is_refused_with_503_and_reaches_nothing()
    {
        await SetModeAsync(NetworkMode.Whitelist);
        await ListAsync("localhost", NetworkListKind.Whitelist);
        _log.Full = true;

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _proxyPort, TestContext.Current.CancellationToken);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(Authed(
            $"GET http://localhost:{_upstreamPort}/things HTTP/1.1\r\nHost: localhost:{_upstreamPort}\r\n\r\n")), TestContext.Current.CancellationToken);
        var response = await ReadToEndAsync(stream);

        Assert.StartsWith("HTTP/1.1 503", response);
        Assert.DoesNotContain("X-Saw", response);
    }

    [Fact]
    public async Task A_plain_http_request_to_a_blocked_host_gets_403()
    {
        await SetModeAsync(NetworkMode.Blacklist);
        await ListAsync("localhost", NetworkListKind.Blacklist);

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _proxyPort, TestContext.Current.CancellationToken);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(Authed($"GET http://localhost:{_upstreamPort}/ HTTP/1.1\r\nHost: localhost:{_upstreamPort}\r\n\r\n")), TestContext.Current.CancellationToken);

        Assert.StartsWith("HTTP/1.1 403", await ReadToEndAsync(stream));
    }

    [Fact]
    public async Task A_client_that_half_closes_after_its_request_still_gets_the_response()
    {
        var (client, status) = await ConnectAsync("localhost");
        using (client)
        {
            Assert.StartsWith("HTTP/1.1 200", status);
            var stream = client.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes("last words"), TestContext.Current.CancellationToken);
            client.Client.Shutdown(SocketShutdown.Send);

            // The upstream echo answers after it sees our EOF; the relay must still carry it back.
            Assert.Equal("last words", await ReadToEndAsync(stream));
        }
        await WaitUntilAsync(() => _proxy!.OpenTunnelCount == 0);
    }

    [Fact]
    public async Task The_cached_policy_expires_on_its_own_after_the_ttl()
    {
        await SetModeAsync(NetworkMode.Blacklist);
        Assert.Equal(NetworkMode.Blacklist, (await _policy.GetAsync(TestContext.Current.CancellationToken)).Mode);

        // Written behind the cache's back: no Invalidate this time.
        await _db.Settings.UpsertAsync(AppSettingKeys.NetworkMode, "whitelist", TestContext.Current.CancellationToken);
        Assert.Equal(NetworkMode.Blacklist, (await _policy.GetAsync(TestContext.Current.CancellationToken)).Mode);

        _clock.Advance(EgressPolicy.CacheTtl + TimeSpan.FromMilliseconds(1));
        Assert.Equal(NetworkMode.Whitelist, (await _policy.GetAsync(TestContext.Current.CancellationToken)).Mode);
    }

    // Shaped like a Node/Express SSE reply whose handler sets Connection: keep-alive
    // itself, as LM Studio's does, whatever the request asked for.
    private const string SseHead =
        "HTTP/1.1 200 OK\r\nX-Powered-By: Express\r\nContent-Type: text/event-stream\r\nConnection: keep-alive\r\n"
        + "Keep-Alive: timeout=5\r\nDate: Mon, 19 Oct 2026 12:00:00 GMT\r\nTransfer-Encoding: chunked\r\n\r\n";

    private const string Stray = "GET http://localhost/stray HTTP/1.1\r\nHost: localhost\r\n\r\n";
    private const string ChunkedBody = "5;name=value\r\nhello\r\nA\r\n0123456789\r\n0\r\nX-Trailer: t\r\n\r\n";

    [Fact]
    public async Task A_streamed_keep_alive_response_reaches_the_client_chunk_by_chunk_saying_close_and_the_next_request_takes_a_new_connection()
    {
        const string request = "{\"stream\":true}";
        var first = Chunk("data: {\"delta\":\"Hel\"}\n\n");
        var second = Chunk("data: {\"delta\":\"lo\"}\n\n");
        const string last = "0\r\n\r\n";
        var clientHasFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upstream = StartUpstream(async connection =>
        {
            await connection.WaitForAsync(request);
            await connection.SendAsync(SseHead + first);
            await clientHasFirst.Task.WaitAsync(TestLimits.Wait);
            await connection.SendAsync(second + last);
            connection.EndResponse();
        });
        var provider = Guid.NewGuid();

        using (var client = await OpenAsync())
        {
            await SendAsync(client, PostHead(upstream.Port, $"Content-Length: {request.Length}", provider) + request);
            var soFar = await ReadUntilAsync(client.GetStream(), text => text.Contains(first, StringComparison.Ordinal));
            clientHasFirst.SetResult();
            var response = soFar + await ReadUntilClosedAsync(client.GetStream());

            var body = AssertClosingHead(response, "HTTP/1.1 200 OK",
                "X-Powered-By: Express", "Content-Type: text/event-stream", "Date: Mon, 19 Oct 2026 12:00:00 GMT", "Transfer-Encoding: chunked");
            Assert.Equal(first + second + last, body);
        }

        using (var again = await OpenAsync())
        {
            await SendAsync(again, PostHead(upstream.Port, $"Content-Length: {request.Length}", provider) + request);
            Assert.StartsWith("HTTP/1.1 200 OK\r\n", await ReadUntilClosedAsync(again.GetStream()));
        }

        Assert.Equal(2, upstream.Connections.Count);
        var row = ("localhost", upstream.Port, NetworkDecision.Advisory, (Guid?)provider);
        Assert.Equal(new[] { row, row }, _log.Entries);
        await WaitUntilAsync(() => _proxy!.OpenTunnelCount == 0);
    }

    [Fact]
    public async Task Headers_the_upstream_names_in_Connection_are_dropped_and_the_rest_kept_in_order()
    {
        var upstream = StartUpstream(async connection =>
        {
            await connection.WaitForAsync("\r\n\r\n");
            await connection.SendAsync(
                "HTTP/1.1 200 OK\r\nX-Keep: 1\r\nConnection: keep-alive, X-Hop\r\nX-Hop: 1\r\nproxy-connection: keep-alive\r\n"
                + "CONNECTION: x-other\r\nX-Other: 2\r\nContent-Length: 2\r\nX-Hopper: 3\r\n\r\nok");
            connection.EndResponse();
        });

        using var client = await OpenAsync();
        await SendAsync(client, Authed($"GET http://localhost:{upstream.Port}/ HTTP/1.1\r\nHost: localhost:{upstream.Port}\r\n\r\n"));
        var response = await ReadUntilClosedAsync(client.GetStream());

        Assert.Equal("ok", AssertClosingHead(response, "HTTP/1.1 200 OK", "X-Keep: 1", "Content-Length: 2", "X-Hopper: 3"));
    }

    [Fact]
    public async Task Interim_responses_pass_unchanged_ahead_of_the_rewritten_final_head_and_a_body_sent_after_100_continue_arrives()
    {
        const string body = "{\"n\":1}";
        const string earlyHints = "HTTP/1.1 103 Early Hints\r\nLink: </style.css>; rel=preload\r\n\r\n";
        var upstream = StartUpstream(async connection =>
        {
            await connection.WaitForAsync("\r\n\r\n");
            await connection.SendAsync("HTTP/1.1 100 Continue\r\n\r\n");
            await connection.WaitForAsync(body);
            await connection.SendAsync(earlyHints + "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: keep-alive\r\n\r\nok");
            connection.EndResponse();
        });

        using var client = await OpenAsync();
        var stream = client.GetStream();
        await SendAsync(client, PostHead(upstream.Port, $"Content-Length: {body.Length}\r\nExpect: 100-continue"));
        Assert.Equal("HTTP/1.1 100 Continue\r\n\r\n", await ReadUntilAsync(stream, text => text.Contains("\r\n\r\n", StringComparison.Ordinal)));

        await SendAsync(client, body);
        var rest = await ReadUntilClosedAsync(stream);
        Assert.StartsWith(earlyHints, rest);
        Assert.Equal("ok", AssertClosingHead(rest[earlyHints.Length..], "HTTP/1.1 200 OK", "Content-Length: 2"));

        client.Client.Shutdown(SocketShutdown.Send);
        var connection = Assert.Single(upstream.Connections);
        await connection.Closed.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);
        Assert.Equal(body, BodyOf(connection.Received));
    }

    [Fact]
    public async Task A_switching_protocols_response_passes_unchanged_and_both_directions_then_relay_raw()
    {
        const string switching = "HTTP/1.1 101 Switching Protocols\r\nUpgrade: echo\r\nConnection: Upgrade\r\n\r\n";
        var upstream = StartUpstream(async connection =>
        {
            await connection.WaitForAsync("\r\n\r\n");
            await connection.SendAsync(switching);
            await connection.WaitForAsync("ping");
            await connection.SendAsync("pong");
            connection.EndResponse();
        });

        using var client = await OpenAsync();
        var stream = client.GetStream();
        await SendAsync(client, Authed($"GET http://localhost:{upstream.Port}/socket HTTP/1.1\r\nHost: localhost:{upstream.Port}\r\nUpgrade: echo\r\n\r\n"));
        Assert.Equal(switching, await ReadUntilAsync(stream, text => text.Contains("\r\n\r\n", StringComparison.Ordinal)));

        await SendAsync(client, "ping");
        Assert.Equal("pong", await ReadUntilClosedAsync(stream));
    }

    [Fact]
    public async Task A_switching_protocols_answer_to_a_request_that_asked_for_no_upgrade_gets_502_and_nothing_more_is_relayed()
    {
        var upstream = StartUpstream(async connection =>
        {
            await connection.WaitForAsync("\r\n\r\n");
            await connection.SendAsync("HTTP/1.1 101 Switching Protocols\r\nUpgrade: echo\r\nConnection: Upgrade\r\n\r\n");
            await connection.Closed;
        });

        using var client = await OpenAsync();
        await SendAsync(client, PostHead(upstream.Port, "Content-Length: 0") + Stray);
        var response = await ReadUntilClosedAsync(client.GetStream());

        Assert.StartsWith("HTTP/1.1 502", response);
        var connection = Assert.Single(upstream.Connections);
        await connection.Closed.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);
        Assert.Equal(string.Empty, BodyOf(connection.Received));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_second_request_on_the_same_connection_never_reaches_the_upstream(bool pipelined)
    {
        var upstream = StartUpstream(async connection =>
        {
            await connection.WaitForAsync("{\"n\":1}");
            await connection.SendAsync("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 2\r\nConnection: keep-alive\r\nKeep-Alive: timeout=5\r\n\r\nok");
            connection.EndResponse();
        });
        var first = PostHead(upstream.Port, "Content-Length: 7") + "{\"n\":1}";
        var second = PostHead(upstream.Port, "Content-Length: 7") + "{\"n\":2}";

        using var client = await OpenAsync();
        string response;
        if (pipelined)
        {
            await SendAsync(client, first + second);
            response = await ReadUntilClosedAsync(client.GetStream());
            client.Client.Shutdown(SocketShutdown.Send);
        }
        else
        {
            await SendAsync(client, first);
            response = await ReadUntilClosedAsync(client.GetStream());
            // The proxy may already have hung up; what matters is where these bytes go.
            try
            {
                await SendAsync(client, second);
                client.Client.Shutdown(SocketShutdown.Send);
            }
            catch (IOException) { }
            catch (SocketException) { }
        }

        var connection = Assert.Single(upstream.Connections);
        await connection.Closed.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", response);
        Assert.EndsWith("\r\n\r\nok", response);

        var received = connection.Received;
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(received, "^POST ", System.Text.RegularExpressions.RegexOptions.Multiline));
        Assert.DoesNotContain("Proxy-Authorization", received, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("http://", received, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("{\"n\":1}", BodyOf(received));
        Assert.Single(upstream.Connections);
    }

    [Theory]
    [InlineData("Content-Length: 11", "hello world", true, new[] { "hello world" + Stray })]
    [InlineData("Content-Length: 11", "hello world", false, new[] { "hello ", "world" + Stray })]
    [InlineData("Content-Length: 5, 5", "hello", true, new[] { "hello" + Stray })]
    [InlineData("Content-Length: 0", "", true, new[] { Stray })]
    [InlineData("", "", true, new[] { Stray })]
    [InlineData("Transfer-Encoding: chunked", ChunkedBody, true, new[] { ChunkedBody + Stray })]
    [InlineData("Transfer-Encoding: chunked", ChunkedBody, false, new[] { "5;name=val", "ue\r\nhel", "lo\r\nA\r\n0123456789\r", "\n0\r\nX-Trailer: t\r\n\r", "\n" + Stray })]
    [InlineData("Transfer-Encoding: gzip, chunked", "3\r\nabc\r\n0\r\n\r\n", true, new[] { "3\r\nabc\r\n0\r\n\r\n" + Stray })]
    public async Task A_request_body_reaches_the_upstream_whole_and_nothing_after_it_does(string framing, string body, bool withHead, string[] writes)
    {
        var upstream = StartUpstream(async connection =>
        {
            await connection.WaitForAsync("\r\n\r\n" + body);
            await connection.SendAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");
            connection.EndResponse();
        });

        using var client = await OpenAsync();
        var head = PostHead(upstream.Port, framing);
        if (withHead)
        {
            await SendAsync(client, head + writes[0]);
        }
        else
        {
            await SendAsync(client, head);
            await WaitUntilAsync(() => upstream.Connections.Count == 1 && upstream.Connections[0].Received.Contains("\r\n\r\n", StringComparison.Ordinal));
            await SendAsync(client, writes[0]);
        }
        foreach (var write in writes.Skip(1))
            await SendAsync(client, write);

        var response = await ReadUntilClosedAsync(client.GetStream());
        client.Client.Shutdown(SocketShutdown.Send);
        var connection = Assert.Single(upstream.Connections);
        await connection.Closed.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);

        Assert.StartsWith("HTTP/1.1 200 OK\r\n", response);
        Assert.Equal(body, BodyOf(connection.Received));
    }

    [Theory]
    [InlineData("Transfer-Encoding: chunked\r\nContent-Length: 5")]
    [InlineData("Transfer-Encoding: gzip")]
    [InlineData("Transfer-Encoding: chunked, gzip")]
    [InlineData("Content-Length: abc")]
    [InlineData("Content-Length: +5")]
    [InlineData("Content-Length: 5\r\nContent-Length: 6")]
    [InlineData("Content-Length: 5, 6")]
    public async Task A_request_whose_body_framing_is_ambiguous_gets_400_and_is_never_forwarded(string framing)
    {
        var upstream = StartUpstream(async connection =>
        {
            await connection.WaitForAsync("\r\n\r\n");
            await connection.SendAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");
            connection.EndResponse();
        });

        using var client = await OpenAsync();
        await SendAsync(client, PostHead(upstream.Port, framing) + "hello");

        Assert.StartsWith("HTTP/1.1 400", await ReadUntilClosedAsync(client.GetStream()));
        Assert.Empty(upstream.Connections);
    }

    [Fact]
    public async Task A_malformed_chunk_ends_the_connection_and_nothing_after_it_is_forwarded()
    {
        var upstream = StartUpstream(_ => Task.CompletedTask);

        using var client = await OpenAsync();
        await SendAsync(client, PostHead(upstream.Port, "Transfer-Encoding: chunked") + "5\r\nhello\r\n");
        await WaitUntilAsync(() => upstream.Connections.Count == 1 && upstream.Connections[0].Received.Contains("hello", StringComparison.Ordinal));
        await SendAsync(client, "ZZ\r\nmore data\r\n0\r\n\r\n");

        // No client EOF and no upstream reply: only the proxy can end this.
        await ReadUntilClosedAsync(client.GetStream());
        var connection = Assert.Single(upstream.Connections);
        await connection.Closed.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);
        Assert.DoesNotContain("more data", connection.Received);
    }

    [Theory]
    [InlineData("SSH-2.0-OpenSSH_9.6\r\n\r\n")]
    [InlineData("HTTP/1.1 OK\r\nContent-Length: 0\r\n\r\n")]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Le")]
    [InlineData("HTTP/1.1 200 OK\r\nX-Big: {big}\r\n\r\n")]
    public async Task A_malformed_truncated_or_oversized_upstream_head_gets_502_and_the_connection_closes(string reply)
    {
        var upstream = StartUpstream(async connection =>
        {
            await connection.WaitForAsync("\r\n\r\n");
            await connection.SendAsync(reply.Replace("{big}", new string('a', 70 * 1024), StringComparison.Ordinal));
            connection.EndResponse();
        });

        using var client = await OpenAsync();
        await SendAsync(client, Authed($"GET http://localhost:{upstream.Port}/ HTTP/1.1\r\nHost: localhost:{upstream.Port}\r\n\r\n"));
        var response = await ReadUntilClosedAsync(client.GetStream());

        Assert.StartsWith("HTTP/1.1 502", response);
        var head = response[..response.IndexOf("\r\n\r\n", StringComparison.Ordinal)].Split("\r\n");
        Assert.Contains(head, line => line.Equals("Connection: close", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Newly_blacklisting_a_host_resets_a_plain_http_response_still_streaming_from_it()
    {
        await SetModeAsync(NetworkMode.Blacklist);
        var first = Chunk("data: {\"delta\":\"Hel\"}\n\n");
        var upstream = StartUpstream(async connection =>
        {
            await connection.WaitForAsync("\r\n\r\n");
            await connection.SendAsync(SseHead + first);
            await connection.Closed;
        });

        using (var client = await OpenAsync())
        {
            await SendAsync(client, Authed($"GET http://localhost:{upstream.Port}/events HTTP/1.1\r\nHost: localhost:{upstream.Port}\r\n\r\n"));
            await ReadUntilAsync(client.GetStream(), text => text.Contains(first, StringComparison.Ordinal));
            Assert.Equal(1, _proxy!.OpenTunnelCount);

            await ListAsync("localhost", NetworkListKind.Blacklist);

            await ReadUntilClosedAsync(client.GetStream());
        }

        await WaitUntilAsync(() => _proxy!.OpenTunnelCount == 0);
        Assert.Contains(_log.Entries, e => e.Decision == NetworkDecision.Blocked && e.Host == "localhost");
    }

    private ScriptedUpstream StartUpstream(Func<UpstreamConnection, Task> script)
    {
        var upstream = new ScriptedUpstream(script);
        _scripted.Add(upstream);
        return upstream;
    }

    private async Task<TcpClient> OpenAsync()
    {
        var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync(IPAddress.Loopback, _proxyPort, TestContext.Current.CancellationToken);
        return client;
    }

    /// <summary>An absolute-form POST carrying proxy credentials, the way a proxied HTTP client sends it.</summary>
    private static string PostHead(int port, string framing, Guid? provider = null)
    {
        return $"POST http://localhost:{port}/v1/chat/completions HTTP/1.1\r\nHost: localhost:{port}\r\n"
            + $"Proxy-Authorization: {Header(new LaunchScope(Provider: provider ?? Guid.NewGuid()))}\r\nContent-Type: application/json\r\n"
            + (framing.Length > 0 ? framing + "\r\n" : string.Empty) + "\r\n";
    }

    private static string Chunk(string data) => $"{data.Length:x}\r\n{data}\r\n";

    private static string BodyOf(string message) => message[(message.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..];

    private static Task SendAsync(TcpClient client, string text)
        => client.GetStream().WriteAsync(Encoding.Latin1.GetBytes(text), TestContext.Current.CancellationToken).AsTask();

    private static async Task<string> ReadUntilAsync(NetworkStream stream, Func<string, bool> done)
    {
        var text = new StringBuilder();
        var buffer = new byte[8192];
        using var cts = new CancellationTokenSource(TestLimits.Wait);
        while (!done(text.ToString()))
        {
            var read = await stream.ReadAsync(buffer, cts.Token);
            if (read == 0) break;
            text.Append(Encoding.Latin1.GetString(buffer, 0, read));
        }
        return text.ToString();
    }

    /// <summary>Everything the proxy sends until it closes; a reset counts as closing.</summary>
    private static async Task<string> ReadUntilClosedAsync(NetworkStream stream)
    {
        var text = new StringBuilder();
        var buffer = new byte[8192];
        using var cts = new CancellationTokenSource(TestLimits.Wait);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer, cts.Token)) > 0)
                text.Append(Encoding.Latin1.GetString(buffer, 0, read));
        }
        catch (IOException) { }
        return text.ToString();
    }

    /// <summary>
    /// Asserts the response head says close, with the status line and every
    /// end-to-end header as listed and in that order; returns the bytes after it.
    /// </summary>
    private static string AssertClosingHead(string response, string statusLine, params string[] endToEndHeaders)
    {
        var end = response.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        Assert.True(end >= 0, "no complete response head");
        var lines = response[..end].Split("\r\n");
        Assert.Equal(statusLine, lines[0]);

        string Name(string line) => line.IndexOf(':') is var colon and > 0 ? line[..colon] : line;
        string Value(string line) => line[(line.IndexOf(':') + 1)..].Trim();
        var hopByHop = new[] { "Connection", "Proxy-Connection", "Keep-Alive" };

        Assert.Equal(endToEndHeaders, lines.Skip(1).Where(l => !hopByHop.Contains(Name(l), StringComparer.OrdinalIgnoreCase)));
        Assert.Equal("close", Value(Assert.Single(lines, l => Name(l).Equals("Connection", StringComparison.OrdinalIgnoreCase))), ignoreCase: true);
        Assert.Equal("close", Value(Assert.Single(lines, l => Name(l).Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase))), ignoreCase: true);
        Assert.DoesNotContain(lines, l => Name(l).Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase));
        return response[(end + 4)..];
    }

    // -- Bounds on what a client can hold open ------------------------------------

    private async Task<(EgressProxy Proxy, int Port)> StartBoundedProxyAsync(EgressLimits limits, Action<EgressProxy>? configure = null, TimeProvider? time = null)
    {
        var proxy = new EgressProxy(new EgressProxyOptions(true, 0) { Limits = limits }, Creds, _policy, _log, NullLogger<EgressProxy>.Instance, PublicResolve, DialUpstream, time);
        configure?.Invoke(proxy);
        _extraProxies.Add(proxy);
        await proxy.StartAsync(CancellationToken.None);
        return (proxy, await proxy.BoundPort.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken));
    }

    private static async Task<TcpClient> OpenSilentAsync(int port)
    {
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, TestContext.Current.CancellationToken);
        return client;
    }

    /// <summary>Whether the server has closed (or reset) the connection within <paramref name="within"/>, sending nothing first.</summary>
    private static async Task<bool> ClosesWithinAsync(TcpClient client, TimeSpan within)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(within);
        try
        {
            return await client.GetStream().ReadAsync(new byte[1], cts.Token) == 0;
        }
        catch (IOException)
        {
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    [Theory]
    [InlineData(SocketError.TooManyOpenSockets)]
    [InlineData(SocketError.ConnectionReset)]
    public async Task A_failed_accept_does_not_end_the_proxy(SocketError error)
    {
        var failures = 2;
        var (proxy, port) = await StartBoundedProxyAsync(new EgressLimits(), p =>
        {
            p.AcceptRetryDelay = TimeSpan.FromMilliseconds(20);
            p.AcceptClient = (listener, ct) => Interlocked.Decrement(ref failures) >= 0
                ? ValueTask.FromException<TcpClient>(new SocketException((int)error))
                : listener.AcceptTcpClientAsync(ct);
        });

        var (client, status) = await ConnectViaAsync(port, "api.example", _upstreamPort);
        using (client)
        {
            Assert.StartsWith("HTTP/1.1 200", status);
            Assert.True(Volatile.Read(ref failures) < 0, "the failed accepts were never staged");
            Assert.False(proxy.ExecuteTask!.IsCompleted);
        }
    }

    [Fact]
    public async Task A_connection_that_sends_no_head_is_closed_after_the_head_timeout()
    {
        var clock = new WatchedClock();
        var (_, port) = await StartBoundedProxyAsync(new EgressLimits(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(15), 10, 10), time: clock);

        using var silent = await OpenSilentAsync(port);
        // The proxy has accepted the connection and is waiting for its head once its deadline exists.
        await clock.TimerCreated.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.False(await ClosesWithinAsync(silent, TimeSpan.FromMilliseconds(100)));

        clock.Advance(TimeSpan.FromSeconds(1));

        Assert.True(await ClosesWithinAsync(silent, TestLimits.Wait));
    }

    [Fact]
    public async Task A_connection_over_the_per_source_cap_is_refused_until_one_closes()
    {
        var (_, port) = await StartBoundedProxyAsync(new EgressLimits(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(1), 2, 100));
        using var first = await OpenSilentAsync(port);
        using var second = await OpenSilentAsync(port);
        using var third = await OpenSilentAsync(port);

        Assert.True(await ClosesWithinAsync(third, TestLimits.Wait));
        Assert.False(await ClosesWithinAsync(first, TimeSpan.FromMilliseconds(300)));
        Assert.False(await ClosesWithinAsync(second, TimeSpan.FromMilliseconds(300)));

        first.Dispose();
        // The slot frees when the proxy notices the close; try until a connection is served.
        var deadline = DateTime.UtcNow + TestLimits.Wait;
        while (true)
        {
            var served = false;
            try
            {
                var (client, status) = await ConnectViaAsync(port, "api.example", _upstreamPort);
                using (client) served = status.StartsWith("HTTP/1.1 200");
            }
            catch (IOException) { }
            if (served) break;
            Assert.True(DateTime.UtcNow < deadline, "a slot never freed after a connection closed");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task A_source_past_its_budget_of_log_rows_is_refused_without_a_row_until_the_budget_refills()
    {
        var (_, port) = await StartBoundedProxyAsync(new EgressLimits { LogRowBurst = 2, LogRowsPerSecond = 0 });

        for (var i = 0; i < 2; i++)
        {
            var (client, status) = await ConnectViaAsync(port, "api.example", _upstreamPort);
            using (client) Assert.StartsWith("HTTP/1.1 200", status);
        }
        var rows = _log.Entries.Count;

        var (refused, refusal) = await ConnectViaAsync(port, "api.example", _upstreamPort);
        using (refused) Assert.StartsWith("HTTP/1.1 429", refusal);
        Assert.Equal(rows, _log.Entries.Count);
    }

    [Fact]
    public void A_log_row_budget_is_per_source_and_refills_over_time()
    {
        long now = 0;
        var budget = new LogRowBudget<IPAddress>(new EgressLimits { LogRowBurst = 2, LogRowsPerSecond = 1 }, () => now);
        var (a, b) = (IPAddress.Parse("10.0.0.1"), IPAddress.Parse("10.0.0.2"));

        Assert.True(budget.TryTake(a));
        Assert.True(budget.TryTake(a));
        Assert.False(budget.TryTake(a));
        Assert.True(budget.TryTake(b));

        now = 1000;
        Assert.True(budget.TryTake(a));
        Assert.False(budget.TryTake(a));
    }

    [Fact]
    public async Task A_connection_over_the_total_cap_is_refused_whatever_its_source()
    {
        var (_, port) = await StartBoundedProxyAsync(new EgressLimits(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(1), 100, 2));
        using var first = await OpenSilentAsync(port);
        using var second = await OpenSilentAsync(port);
        using var third = await OpenSilentAsync(port);

        Assert.True(await ClosesWithinAsync(third, TestLimits.Wait));
        Assert.False(await ClosesWithinAsync(first, TimeSpan.FromMilliseconds(300)));
    }

    [Fact]
    public async Task A_tunnel_with_no_traffic_is_reset_after_the_idle_timeout_and_one_with_traffic_is_not()
    {
        var clock = new FakeTimeProvider();
        var (_, port) = await StartBoundedProxyAsync(new EgressLimits(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(10), 10, 10), time: clock);
        // A tunnel's idle timer exists before the proxy answers its CONNECT, so the clock can move as soon as both are open.
        var (busy, busyStatus) = await ConnectViaAsync(port, "api.example", _upstreamPort);
        var (idle, idleStatus) = await ConnectViaAsync(port, "api.example", _upstreamPort);
        using (busy)
        using (idle)
        {
            Assert.StartsWith("HTTP/1.1 200", busyStatus);
            Assert.StartsWith("HTTP/1.1 200", idleStatus);

            // Well past the idle timeout in total, but never idle for that long.
            for (var i = 0; i < 10; i++)
            {
                clock.Advance(TimeSpan.FromSeconds(150));
                Assert.Equal("ping", await EchoAsync(busy, "ping"));
            }

            // The idle timeout is far longer than this wait, so only the fake clock can have closed it.
            Assert.True(await ClosesWithinAsync(idle, TestLimits.Wait));
            Assert.Equal("still here", await EchoAsync(busy, "still here"));
        }
    }

    // -- Agents' preview hostnames ------------------------------------------------

    /// <summary>A proxy whose web port, ILD's own, is the test's upstream.</summary>
    private async Task<int> StartProxyWithWebPortAsync()
    {
        var proxy = new EgressProxy(new EgressProxyOptions(true, 0) { WebPort = _upstreamPort, PreviewsEnabled = true }, Creds, _policy, _log, NullLogger<EgressProxy>.Instance, PublicResolve, DialUpstream);
        _extraProxies.Add(proxy);
        await proxy.StartAsync(CancellationToken.None);
        return await proxy.BoundPort.WaitAsync(TestLimits.Wait);
    }

    [Fact]
    public async Task A_preview_hostname_goes_to_ilds_web_port_whatever_the_network_policy_blocks()
    {
        await SetModeAsync(NetworkMode.Whitelist);
        var port = await StartProxyWithWebPortAsync();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, TestContext.Current.CancellationToken);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(Authed("GET http://wi-12.preview.ild/page?x=1 HTTP/1.1\r\nHost: wi-12.preview.ild\r\n\r\n")), TestContext.Current.CancellationToken);
        var response = await ReadToEndAsync(stream).WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);

        Assert.StartsWith("HTTP/1.1 200 OK", response);
        Assert.Contains("X-Saw: GET /page?x=1 HTTP/1.1", response);
        Assert.DoesNotContain(_log.Entries, e => e.Host.Contains("preview.ild", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_preview_hostname_over_https_is_refused_saying_to_use_http()
    {
        var port = await StartProxyWithWebPortAsync();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, TestContext.Current.CancellationToken);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(Authed("CONNECT wi-12.preview.ild:443 HTTP/1.1\r\nHost: wi-12.preview.ild:443\r\n\r\n")), TestContext.Current.CancellationToken);
        var response = await ReadToEndAsync(stream).WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);

        Assert.StartsWith("HTTP/1.1 400", response);
        Assert.Contains("plain http://", response);
    }

    [Fact]
    public async Task A_preview_hostname_with_no_web_port_is_refused_and_never_resolved()
    {
        var proxy = new EgressProxy(new EgressProxyOptions(true, 0) { PreviewsEnabled = true }, Creds, _policy, _log, NullLogger<EgressProxy>.Instance, PublicResolve, DialUpstream);
        _extraProxies.Add(proxy);
        await proxy.StartAsync(CancellationToken.None);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, await proxy.BoundPort.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(Authed("GET http://wi-12.preview.ild/ HTTP/1.1\r\nHost: wi-12.preview.ild\r\n\r\n")), TestContext.Current.CancellationToken);
        var response = await ReadToEndAsync(stream).WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);

        Assert.StartsWith("HTTP/1.1 400", response);
        Assert.Contains("no plain-HTTP port", response);
    }

    [Theory]
    [InlineData(".example.com")]
    [InlineData("*.com")]
    public async Task A_host_written_as_a_pattern_is_refused_and_logged_as_blocked(string host)
    {
        var (client, status) = await ConnectAsync(host);
        using var _ = client;

        Assert.Contains("400", status);
        var entry = Assert.Single(_log.Entries, e => e.Host == host);
        Assert.Equal(NetworkDecision.Blocked, entry.Decision);
        Assert.Equal("malformed host name", Assert.Single(_log.Reasons));
    }

    [Fact]
    public async Task A_preview_hostname_is_a_404_and_reaches_nothing_when_previews_are_off()
    {
        var proxy = new EgressProxy(new EgressProxyOptions(true, 0) { WebPort = _upstreamPort }, Creds, _policy, _log, NullLogger<EgressProxy>.Instance, PublicResolve, DialUpstream);
        _extraProxies.Add(proxy);
        await proxy.StartAsync(CancellationToken.None);

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, await proxy.BoundPort.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(Authed("GET http://wi-12.preview.ild/api/v1/auth/me HTTP/1.1\r\nHost: wi-12.preview.ild\r\n\r\n")), TestContext.Current.CancellationToken);
        var response = await ReadToEndAsync(stream).WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);

        Assert.StartsWith("HTTP/1.1 404", response);
        Assert.DoesNotContain("X-Saw", response);
    }

    /// <summary>
    /// An upstream that records every byte each connection sends it, until that
    /// connection closes, while a per-test script decides what to answer.
    /// </summary>
    private sealed class ScriptedUpstream : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly List<UpstreamConnection> _connections = new();

        public ScriptedUpstream(Func<UpstreamConnection, Task> script)
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptAsync(script);
        }

        public int Port { get; }

        public IReadOnlyList<UpstreamConnection> Connections
        {
            get { lock (_connections) return _connections.ToList(); }
        }

        private async Task AcceptAsync(Func<UpstreamConnection, Task> script)
        {
            while (true)
            {
                TcpClient tcp;
                try { tcp = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch (Exception) { return; }
                var connection = new UpstreamConnection(tcp);
                lock (_connections) _connections.Add(connection);
                _ = Task.Run(async () =>
                {
                    using (tcp)
                    {
                        var recording = connection.RecordUntilClosedAsync(_cts.Token);
                        try { await script(connection); }
                        catch (Exception) { }
                        await recording;
                    }
                });
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
        }
    }

    private sealed class UpstreamConnection
    {
        private readonly TcpClient _tcp;
        private readonly MemoryStream _received = new();
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public UpstreamConnection(TcpClient tcp) => _tcp = tcp;

        public string Received
        {
            get { lock (_received) return Encoding.Latin1.GetString(_received.ToArray()); }
        }

        /// <summary>Completes once the proxy has closed (or reset) its side.</summary>
        public Task Closed => _closed.Task;

        public Task WaitForAsync(string text) => WaitUntilAsync(() => Received.Contains(text, StringComparison.Ordinal));

        public Task SendAsync(string text) => _tcp.GetStream().WriteAsync(Encoding.Latin1.GetBytes(text)).AsTask();

        /// <summary>
        /// Half-closes after a response, as a server does on Connection: close,
        /// while still recording whatever the proxy sends afterwards.
        /// </summary>
        public void EndResponse() => _tcp.Client.Shutdown(SocketShutdown.Send);

        public async Task RecordUntilClosedAsync(CancellationToken ct)
        {
            var buffer = new byte[8192];
            try
            {
                int read;
                while ((read = await _tcp.GetStream().ReadAsync(buffer, ct)) > 0)
                    lock (_received) _received.Write(buffer, 0, read);
            }
            catch (Exception) { }
            finally
            {
                _closed.TrySetResult();
            }
        }
    }

    internal static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TestLimits.Wait;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "condition not met in time");
            await Task.Delay(20);
        }
    }

    private sealed class CountingResolver
    {
        private readonly Func<string, IPAddress[]> _map;
        private int _calls;
        private readonly List<string> _hosts = new();

        public CountingResolver(Func<string, IPAddress[]> map) => _map = map;

        public int Calls => Volatile.Read(ref _calls);

        public IReadOnlyList<string> Hosts { get { lock (_hosts) return _hosts.ToList(); } }

        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            lock (_hosts) _hosts.Add(host);
            return Task.FromResult(_map(host));
        }
    }

    private async Task<int> StartProxyAsync(CountingResolver? resolver, EgressProxyOptions? options = null)
    {
        var proxy = new EgressProxy(options ?? new EgressProxyOptions(true, 0), Creds, _policy, _log, NullLogger<EgressProxy>.Instance,
            resolver is null ? PublicResolve : resolver.ResolveAsync, DialUpstream);
        await proxy.StartAsync(CancellationToken.None);
        _extraProxies.Add(proxy);
        return await proxy.BoundPort.WaitAsync(TestLimits.Wait);
    }


    private async Task<(TcpClient Client, string StatusLine)> ConnectViaAsync(int proxyPort, string host, int port)
    {
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxyPort);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(Authed($"CONNECT {host}:{port} HTTP/1.1\r\nHost: {host}:{port}\r\n\r\n")));
        var status = await ReadLineAsync(stream);
        while ((await ReadLineAsync(stream)).Length > 0) { }
        return (client, status);
    }

    private async Task<string> ConnectWithAsync(int proxyPort, string? authorization)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxyPort, TestContext.Current.CancellationToken);
        var stream = client.GetStream();
        var header = authorization is null ? string.Empty : $"Proxy-Authorization: {authorization}\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT api.example:{_upstreamPort} HTTP/1.1\r\nHost: api.example:{_upstreamPort}\r\n{header}\r\n"), TestContext.Current.CancellationToken);
        return await ReadToEndAsync(stream);
    }

    [Fact]
    public async Task A_client_without_a_credential_is_refused_and_nothing_is_dialled()
    {
        var response = await ConnectWithAsync(_proxyPort, authorization: null);

        Assert.StartsWith("HTTP/1.1 407", response);
        Assert.Contains("Proxy-Authenticate: Basic", response);
        Assert.Equal(0, _dials);
        // No launch asked, so the log every run shares gets no row for a host anyone can make up.
        Assert.Empty(_log.Entries);
    }

    [Fact]
    public async Task A_plain_request_without_a_credential_and_a_tls_flow_are_refused_too()
    {
        using (var client = await OpenAsync())
        {
            await SendAsync(client, $"GET http://localhost:{_upstreamPort}/ HTTP/1.1\r\nHost: localhost:{_upstreamPort}\r\n\r\n");
            Assert.StartsWith("HTTP/1.1 407", await ReadToEndAsync(client.GetStream()));
        }

        // A redirected flow has no header to carry a credential in, so it is told access_denied.
        using (var client = await OpenAsync())
        {
            await client.GetStream().WriteAsync(TlsClientHelloTests.Build("api.example"), TestContext.Current.CancellationToken);
            Assert.Equal([0x15, 0x03, 0x01, 0x00, 0x02, 0x02, 0x31], Encoding.Latin1.GetBytes(await ReadToEndAsync(client.GetStream())));
        }
        Assert.Equal(0, _dials);
    }

    [Theory]
    [InlineData("provider")]
    [InlineData("installer")]
    public async Task A_scope_the_client_wrote_itself_is_refused(string kind)
    {
        // What the proxy used to believe: the provider's id or an installer zone, in the clear.
        var victim = Guid.NewGuid();
        await _db.Providers.CreateWithAgentAsync(new AiProvider { Id = victim, Name = "victim", Type = "claude-code", BaseUrl = "", Model = "" });
        var claim = kind == "provider" ? $"provider:{victim}" : "installer:agents";
        await ListAsync("api.example", NetworkListKind.Whitelist, kind == "provider" ? victim : null);

        var response = await ConnectWithAsync(_proxyPort, "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(claim)));

        Assert.StartsWith("HTTP/1.1 407", response);
        Assert.Equal(0, _dials);
    }

    [Fact]
    public async Task A_token_signed_with_another_key_is_refused()
    {
        var other = new EgressCredentials(new byte[32]);
        var token = other.Mint(new LaunchScope(Installer: "agents"));

        var response = await ConnectWithAsync(_proxyPort, "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"ild:{token}")));

        Assert.StartsWith("HTTP/1.1 407", response);
    }

    [Fact]
    public async Task A_launchs_scope_comes_from_its_token_and_survives_a_restart()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ild-egress-" + Guid.NewGuid().ToString("N"));
        try
        {
            var keyFile = Path.Combine(directory, "proxy.key");
            var provider = Guid.NewGuid();
            await SetModeAsync(NetworkMode.Whitelist);
            await _db.Providers.CreateWithAgentAsync(new AiProvider { Id = provider, Name = "mine", Type = "claude-code", BaseUrl = "", Model = "" });
            await ListAsync("api.example", NetworkListKind.Whitelist, provider);

            var token = EgressCredentials.Load(keyFile).Mint(new LaunchScope(Provider: provider));
            var header = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"ild:{token}"));

            // ILD restarts: a new credentials object over the same key file, and a new proxy.
            var restarted = new EgressProxy(new EgressProxyOptions(true, 0), EgressCredentials.Load(keyFile), _policy, _log, NullLogger<EgressProxy>.Instance, PublicResolve, DialUpstream);
            _extraProxies.Add(restarted);
            await restarted.StartAsync(CancellationToken.None);
            var port = await restarted.BoundPort.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);

            Assert.StartsWith("HTTP/1.1 200", await ConnectStatusAsync(port, header));
            // The provider's entry applied, though the client never said which provider it was.
            Assert.Equal(("api.example", _upstreamPort, NetworkDecision.Allowed, (Guid?)provider), Assert.Single(_log.Entries));
            // Without the token, the same host under the same whitelist is not reached.
            Assert.StartsWith("HTTP/1.1 407", await ConnectWithAsync(port, authorization: null));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private async Task<string> ConnectStatusAsync(int proxyPort, string authorization)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxyPort, TestContext.Current.CancellationToken);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT api.example:{_upstreamPort} HTTP/1.1\r\nHost: api.example:{_upstreamPort}\r\nProxy-Authorization: {authorization}\r\n\r\n"), TestContext.Current.CancellationToken);
        return await ReadLineAsync(stream);
    }

    [Fact]
    public async Task A_client_the_options_do_not_accept_is_dropped_before_it_is_read()
    {
        var port = await StartProxyAsync(null, new EgressProxyOptions(true, 0) { AcceptsClient = _ => false });

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, TestContext.Current.CancellationToken);
        await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(Authed($"CONNECT api.example:{_upstreamPort} HTTP/1.1\r\nHost: x\r\n\r\n")), TestContext.Current.CancellationToken);

        Assert.Equal(string.Empty, await ReadToEndAsync(client.GetStream()));
        Assert.Empty(_log.Entries);
    }

    [Theory]
    [InlineData(RunHostKind.Local, "127.0.0.1", true)]
    [InlineData(RunHostKind.Kubernetes, "203.0.113.5", true)]
    [InlineData(RunHostKind.Container, "127.0.0.1", true)]
    [InlineData(RunHostKind.Container, "10.213.7.2", true)]
    [InlineData(RunHostKind.Container, "10.214.0.2", false)]
    [InlineData(RunHostKind.Container, "192.168.1.50", false)]
    [InlineData(RunHostKind.Container, "172.18.0.3", false)]
    public void On_the_container_host_only_loopback_and_the_subnet_pool_are_served(RunHostKind kind, string client, bool served)
    {
        var accepts = EgressProxyOptions.ClientFilterFor(kind, _ => null);

        Assert.Equal(served, accepts?.Invoke(IPAddress.Parse(client)) ?? true);
    }

    [Fact]
    public void The_container_filter_follows_the_configured_pool()
    {
        var accepts = EgressProxyOptions.ClientFilterFor(RunHostKind.Container, name => name == ContainerRunHostOptions.SubnetPoolSetting ? "172.30.0.0/20" : null)!;

        Assert.True(accepts(IPAddress.Parse("172.30.15.9")));
        Assert.False(accepts(IPAddress.Parse("10.213.0.9")));
    }

    private static readonly IPAddress[] Private10 = { IPAddress.Parse("10.1.2.3") };

    [Theory]
    [InlineData(NetworkMode.Monitor, false, false, NetworkDecision.Advisory)]
    [InlineData(NetworkMode.Blacklist, false, false, NetworkDecision.Allowed)]
    [InlineData(NetworkMode.Whitelist, true, true, NetworkDecision.Allowed)]
    public async Task A_name_that_resolves_to_a_private_address_connects_when_the_mode_and_lists_allow_it(
        NetworkMode mode, bool listed, bool whitelist, NetworkDecision expected)
    {
        await SetModeAsync(mode);
        if (listed) await ListAsync("status.lan.example", whitelist ? NetworkListKind.Whitelist : NetworkListKind.Blacklist);
        var resolver = new CountingResolver(_ => Private10);
        var port = await StartProxyAsync(resolver);

        var (client, status) = await ConnectViaAsync(port, "status.lan.example", _upstreamPort);
        using (client)
        {
            Assert.StartsWith("HTTP/1.1 200", status);
            Assert.Equal("through the seam", await EchoAsync(client, "through the seam"));
        }

        Assert.Equal(("status.lan.example", _upstreamPort, expected, (Guid?)null), Assert.Single(_log.Entries));
    }

    [Theory]
    [InlineData(NetworkMode.Blacklist, NetworkListKind.Blacklist, true)]
    [InlineData(NetworkMode.Whitelist, NetworkListKind.Whitelist, false)]
    public async Task A_host_the_lists_refuse_is_never_resolved(
        NetworkMode mode, NetworkListKind kind, bool listed)
    {
        await SetModeAsync(mode);
        if (listed) await ListAsync("status.lan.example", kind);
        else await ListAsync("other.example", kind);
        var resolver = new CountingResolver(_ => Private10);
        var port = await StartProxyAsync(resolver);

        var (client, status) = await ConnectViaAsync(port, "status.lan.example", _upstreamPort);
        using (client)
        {
            Assert.StartsWith("HTTP/1.1 403", status);
            var body = await ReadToEndAsync(client.GetStream());
            Assert.Contains("blocks status.lan.example", body);
        }

        Assert.Equal(0, resolver.Calls);
        Assert.Equal(("status.lan.example", _upstreamPort, NetworkDecision.Blocked, (Guid?)null), Assert.Single(_log.Entries));
    }

    [Theory]
    [InlineData("10.1.2.3")]
    [InlineData("192.168.1.5")]
    [InlineData("169.254.169.254")]
    [InlineData("[fd00::1]")]
    public async Task A_private_address_literal_is_judged_only_by_the_mode_without_protected_destinations(string literal)
    {
        var port = await StartProxyAsync(null);

        var (client, status) = await ConnectViaAsync(port, literal, _upstreamPort);
        using (client)
        {
            Assert.StartsWith("HTTP/1.1 200", status);
            Assert.Equal("through the seam", await EchoAsync(client, "through the seam"));
        }

        Assert.Equal(NetworkDecision.Advisory, Assert.Single(_log.Entries).Decision);
    }

    [Fact]
    public async Task A_name_is_resolved_once_and_the_resolved_address_is_dialled()
    {
        var resolver = new CountingResolver(_ => Private10);
        var port = await StartProxyAsync(resolver);

        var (client, status) = await ConnectViaAsync(port, "no-such-host.invalid", _upstreamPort);
        using (client)
        {
            Assert.StartsWith("HTTP/1.1 200", status);
            Assert.Equal("through the seam", await EchoAsync(client, "through the seam"));
        }

        Assert.Equal(1, resolver.Calls);
        Assert.Equal(("no-such-host.invalid", _upstreamPort, NetworkDecision.Advisory, (Guid?)null), Assert.Single(_log.Entries));
    }

    [Fact]
    public async Task A_name_that_does_not_resolve_is_a_502_and_the_list_decision_is_still_recorded()
    {
        var port = await StartProxyAsync(new CountingResolver(_ => throw new SocketException((int)SocketError.HostNotFound)));

        var (client, status) = await ConnectViaAsync(port, "gone.example", 443);
        client.Dispose();

        Assert.StartsWith("HTTP/1.1 502", status);
        Assert.Equal(("gone.example", 443, NetworkDecision.Advisory, (Guid?)null), Assert.Single(_log.Entries));
    }

    private async Task<(TcpClient Client, string Status)> TunnelAsync(string host, int port, byte[]? sameWrite = null)
    {
        var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync(IPAddress.Loopback, _proxyPort, TestContext.Current.CancellationToken);
        var stream = client.GetStream();
        var head = Encoding.ASCII.GetBytes(Authed($"CONNECT {host}:{port} HTTP/1.1\r\nHost: {host}:{port}\r\n\r\n"));
        await stream.WriteAsync(sameWrite is null ? head : head.Concat(sameWrite).ToArray(), TestContext.Current.CancellationToken);
        var status = await ReadLineAsync(stream);
        while ((await ReadLineAsync(stream)).Length > 0) { }
        return (client, status);
    }

    private static async Task WriteInPiecesAsync(TcpClient client, byte[] bytes, int firstPiece)
    {
        var stream = client.GetStream();
        await stream.WriteAsync(bytes.AsMemory(0, firstPiece), TestContext.Current.CancellationToken);
        await stream.FlushAsync(TestContext.Current.CancellationToken);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        await stream.WriteAsync(bytes.AsMemory(firstPiece), TestContext.Current.CancellationToken);
    }

    private ScriptedUpstream HoldingUpstream() => StartUpstream(connection => connection.Closed);

    /// <summary>The client's tunnel ends with the TLS access_denied alert, and the upstream has been sent nothing.</summary>
    private static async Task AssertRefusedAsync(TcpClient client, ScriptedUpstream upstream)
    {
        var closing = await ReadToEndAsync(client.GetStream());
        Assert.Equal('\u0015', closing[0]);
        await WaitUntilAsync(() => upstream.Connections.Count == 1);
        var connection = upstream.Connections[0];
        await connection.Closed.WaitAsync(TestLimits.Wait);
        Assert.Equal(string.Empty, connection.Received);
    }

    public static TheoryData<string> Deliveries => new() { "one write", "two writes", "with the CONNECT" };

    [Theory]
    [MemberData(nameof(Deliveries))]
    public async Task A_tls_name_matching_the_connect_host_passes_and_reaches_the_upstream_unchanged(string delivery)
    {
        await SetModeAsync(NetworkMode.Whitelist);
        await ListAsync("api.example", NetworkListKind.Whitelist);
        var upstream = HoldingUpstream();
        var hello = TlsClientHelloTests.Build("API.example");

        var (client, status) = await TunnelAsync("api.example", upstream.Port, delivery == "with the CONNECT" ? hello : null);
        using (client)
        {
            Assert.StartsWith("HTTP/1.1 200", status);
            if (delivery == "two writes") await WriteInPiecesAsync(client, hello, 7);
            else if (delivery == "one write") await client.GetStream().WriteAsync(hello, TestContext.Current.CancellationToken);

            await WaitUntilAsync(() => upstream.Connections.Count == 1 && upstream.Connections[0].Received.Length == hello.Length);
            Assert.Equal(Encoding.Latin1.GetString(hello), upstream.Connections[0].Received);
        }

        Assert.Equal(("api.example", upstream.Port, NetworkDecision.Allowed, (Guid?)null), Assert.Single(_log.Entries));
    }

    [Theory]
    [InlineData(NetworkMode.Whitelist)]
    [InlineData(NetworkMode.Blacklist)]
    public async Task A_tls_name_other_than_the_connect_host_is_refused_and_none_of_the_hello_reaches_the_upstream(NetworkMode mode)
    {
        await SetModeAsync(mode);
        if (mode == NetworkMode.Whitelist) await ListAsync("api.example", NetworkListKind.Whitelist);
        var upstream = HoldingUpstream();

        var (client, status) = await TunnelAsync("api.example", upstream.Port);
        using (client)
        {
            Assert.StartsWith("HTTP/1.1 200", status);
            await client.GetStream().WriteAsync(TlsClientHelloTests.Build("other.example"), TestContext.Current.CancellationToken);
            await AssertRefusedAsync(client, upstream);
        }

        await WaitUntilAsync(() => _log.Entries.Count == 2);
        Assert.Equal(("api.example", upstream.Port, NetworkDecision.Blocked, (Guid?)null), _log.Entries[1]);
        Assert.Equal("TLS name other.example differs from the host asked for", _log.Reasons[1]);
    }

    [Fact]
    public async Task A_differing_tls_name_in_monitor_mode_passes_and_is_recorded_as_advisory_with_the_reason()
    {
        await SetModeAsync(NetworkMode.Monitor);
        var upstream = HoldingUpstream();
        var hello = TlsClientHelloTests.Build("other.example");

        var (client, _) = await TunnelAsync("api.example", upstream.Port);
        using (client)
        {
            await client.GetStream().WriteAsync(hello, TestContext.Current.CancellationToken);
            await WaitUntilAsync(() => upstream.Connections.Count == 1 && upstream.Connections[0].Received.Length == hello.Length);
        }

        await WaitUntilAsync(() => _log.Entries.Count == 2);
        Assert.Equal(("api.example", upstream.Port, NetworkDecision.Advisory, (Guid?)null), _log.Entries[1]);
        Assert.Equal("TLS name other.example differs from the host asked for", _log.Reasons[1]);
    }

    [Fact]
    public async Task A_hello_with_no_server_name_is_refused_for_a_host_name()
    {
        await SetModeAsync(NetworkMode.Blacklist);
        var upstream = HoldingUpstream();

        var (client, _) = await TunnelAsync("api.example", upstream.Port);
        using (client)
        {
            await client.GetStream().WriteAsync(TlsClientHelloTests.Build(null), TestContext.Current.CancellationToken);
            await AssertRefusedAsync(client, upstream);
        }

        await WaitUntilAsync(() => _log.Entries.Count == 2);
        Assert.Equal(NetworkDecision.Blocked, _log.Entries[1].Decision);
        Assert.Contains("names no server", _log.Reasons[1]);
    }

    [Fact]
    public async Task A_hello_with_no_server_name_is_allowed_for_an_ip_literal()
    {
        var upstream = HoldingUpstream();
        var hello = TlsClientHelloTests.Build(null);

        var (client, _) = await TunnelAsync("203.0.113.50", upstream.Port);
        using (client)
        {
            await client.GetStream().WriteAsync(hello, TestContext.Current.CancellationToken);
            await WaitUntilAsync(() => upstream.Connections.Count == 1 && upstream.Connections[0].Received.Length == hello.Length);
        }

        Assert.Equal("203.0.113.50", Assert.Single(_log.Entries).Host);
    }

    [Theory]
    [InlineData("listed.example", true)]
    [InlineData("unlisted.example", false)]
    public async Task A_server_name_sent_to_an_ip_literal_is_judged_by_the_lists_under_that_name(string name, bool passes)
    {
        await SetModeAsync(NetworkMode.Whitelist);
        await ListAsync("203.0.113.50", NetworkListKind.Whitelist);
        await ListAsync("listed.example", NetworkListKind.Whitelist);
        var upstream = HoldingUpstream();
        var hello = TlsClientHelloTests.Build(name);

        var (client, _) = await TunnelAsync("203.0.113.50", upstream.Port);
        using (client)
        {
            await client.GetStream().WriteAsync(hello, TestContext.Current.CancellationToken);
            if (passes)
                await WaitUntilAsync(() => upstream.Connections.Count == 1 && upstream.Connections[0].Received.Length == hello.Length);
            else
                await AssertRefusedAsync(client, upstream);
        }

        await WaitUntilAsync(() => _log.Entries.Count == 2);
        Assert.Equal((name, upstream.Port, passes ? NetworkDecision.Allowed : NetworkDecision.Blocked, (Guid?)null), _log.Entries[1]);
    }

    [Fact]
    public async Task A_tunnel_to_an_ip_literal_is_judged_under_its_server_name_when_the_lists_change()
    {
        await SetModeAsync(NetworkMode.Whitelist);
        await ListAsync("203.0.113.50", NetworkListKind.Whitelist);
        await ListAsync("listed.example", NetworkListKind.Whitelist);
        var upstream = HoldingUpstream();
        var hello = TlsClientHelloTests.Build("listed.example");

        var (client, _) = await TunnelAsync("203.0.113.50", upstream.Port);
        using (client)
        {
            await client.GetStream().WriteAsync(hello, TestContext.Current.CancellationToken);
            await WaitUntilAsync(() => upstream.Connections.Count == 1 && upstream.Connections[0].Received.Length == hello.Length);

            await SetModeAsync(NetworkMode.Blacklist);
            await ListAsync("listed.example", NetworkListKind.Blacklist);

            var buffer = new byte[16];
            using var cts = new CancellationTokenSource(TestLimits.Wait);
            try { Assert.Equal(0, await client.GetStream().ReadAsync(buffer, cts.Token)); }
            catch (IOException) { }
        }

        await WaitUntilAsync(() => _proxy!.OpenTunnelCount == 0);
        Assert.Contains(_log.Entries, e => e.Decision == NetworkDecision.Blocked && e.Host == "listed.example");
    }

    [Fact]
    public async Task A_tunnel_judged_under_its_server_name_is_still_reset_when_its_ip_is_delisted()
    {
        await SetModeAsync(NetworkMode.Whitelist);
        var ip = await ListAsync("203.0.113.50", NetworkListKind.Whitelist);
        await ListAsync("listed.example", NetworkListKind.Whitelist);
        var upstream = HoldingUpstream();
        var hello = TlsClientHelloTests.Build("listed.example");

        var (client, _) = await TunnelAsync("203.0.113.50", upstream.Port);
        using (client)
        {
            await client.GetStream().WriteAsync(hello, TestContext.Current.CancellationToken);
            await WaitUntilAsync(() => upstream.Connections.Count == 1 && upstream.Connections[0].Received.Length == hello.Length);
            await WaitUntilAsync(() => _log.Entries.Count == 2);

            await _db.Network.DeleteEntryAsync(ip.Id, TestContext.Current.CancellationToken);
            _policy.Invalidate();

            var buffer = new byte[16];
            using var cts = new CancellationTokenSource(TestLimits.Wait);
            try { Assert.Equal(0, await client.GetStream().ReadAsync(buffer, cts.Token)); }
            catch (IOException) { }
        }

        await WaitUntilAsync(() => _proxy!.OpenTunnelCount == 0);
        Assert.Single(_log.Entries, e => e.Decision == NetworkDecision.Blocked && e.Host == "203.0.113.50");
    }

    [Fact]
    public async Task Bytes_that_are_not_tls_pass_unchanged()
    {
        await SetModeAsync(NetworkMode.Whitelist);
        await ListAsync("db.example", NetworkListKind.Whitelist);
        var upstream = HoldingUpstream();

        var (client, _) = await TunnelAsync("db.example", upstream.Port);
        using (client)
        {
            await client.GetStream().WriteAsync("PING\r\n"u8.ToArray(), TestContext.Current.CancellationToken);
            await WaitUntilAsync(() => upstream.Connections.Count == 1);
            await upstream.Connections[0].WaitForAsync("PING\r\n");
        }

        Assert.Equal(NetworkDecision.Allowed, Assert.Single(_log.Entries).Decision);
    }

    [Fact]
    public async Task A_server_that_speaks_first_reaches_the_client_before_the_client_sends_anything()
    {
        await SetModeAsync(NetworkMode.Whitelist);
        await ListAsync("mail.example", NetworkListKind.Whitelist);
        var upstream = StartUpstream(async connection =>
        {
            await connection.SendAsync("220 hello\r\n");
            await connection.Closed;
        });

        var (client, _) = await TunnelAsync("mail.example", upstream.Port);
        using (client)
        {
            Assert.Equal("220 hello", await ReadLineAsync(client.GetStream()));
            Assert.Equal(1, _proxy!.OpenTunnelCount);
        }
    }

    [Fact]
    public async Task A_client_hello_larger_than_the_first_read_buffer_passes_over_several_writes()
    {
        await SetModeAsync(NetworkMode.Whitelist);
        await ListAsync("api.example", NetworkListKind.Whitelist);
        var upstream = HoldingUpstream();
        var hello = TlsClientHelloTests.Build("api.example", padding: 9000);
        Assert.True(hello.Length > 8192);

        var (client, _) = await TunnelAsync("api.example", upstream.Port);
        using (client)
        {
            var stream = client.GetStream();
            for (var offset = 0; offset < hello.Length; offset += 3000)
            {
                await stream.WriteAsync(hello.AsMemory(offset, Math.Min(3000, hello.Length - offset)), TestContext.Current.CancellationToken);
                await stream.FlushAsync(TestContext.Current.CancellationToken);
                await Task.Delay(50, TestContext.Current.CancellationToken);
            }
            await WaitUntilAsync(() => upstream.Connections.Count == 1 && upstream.Connections[0].Received.Length == hello.Length);
            Assert.Equal(Encoding.Latin1.GetString(hello), upstream.Connections[0].Received);
        }
    }

    [Fact]
    public async Task A_client_that_half_closes_inside_a_hello_sends_nothing_of_it_to_the_upstream()
    {
        await SetModeAsync(NetworkMode.Whitelist);
        await ListAsync("api.example", NetworkListKind.Whitelist);
        var upstream = HoldingUpstream();
        var hello = TlsClientHelloTests.Build("other.example");

        var (client, _) = await TunnelAsync("api.example", upstream.Port);
        using (client)
        {
            await client.GetStream().WriteAsync(hello.AsMemory(0, hello.Length - 10), TestContext.Current.CancellationToken);
            await Task.Delay(100, TestContext.Current.CancellationToken);
            client.Client.Shutdown(SocketShutdown.Send);

            await WaitUntilAsync(() => upstream.Connections.Count == 1);
            await Task.Delay(200, TestContext.Current.CancellationToken);
            Assert.Equal(string.Empty, upstream.Connections[0].Received);
        }

        await upstream.Connections[0].Closed.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);
        Assert.Equal(string.Empty, upstream.Connections[0].Received);
    }

    [Fact]
    public async Task A_client_hello_larger_than_the_proxy_reads_is_refused()
    {
        await SetModeAsync(NetworkMode.Whitelist);
        await ListAsync("api.example", NetworkListKind.Whitelist);
        var upstream = HoldingUpstream();

        var (client, _) = await TunnelAsync("api.example", upstream.Port);
        using (client)
        {
            await client.GetStream().WriteAsync(new byte[] { 0x16, 0x03, 0x01, 0xFF, 0xFF }, TestContext.Current.CancellationToken);
            await AssertRefusedAsync(client, upstream);
        }

        await WaitUntilAsync(() => _log.Entries.Count == 2);
        Assert.Contains("larger", _log.Reasons[1]);
    }

    private sealed class RecordingLog : INetworkLogRecorder
    {
        private readonly List<(string Host, int Port, NetworkDecision Decision, Guid? Provider)> _entries = new();
        private readonly List<string?> _reasons = new();
        private readonly List<string?> _installers = new();
        private readonly List<LogOwner> _owners = new();

        public IReadOnlyList<(string Host, int Port, NetworkDecision Decision, Guid? Provider)> Entries
        {
            get { lock (_entries) return _entries.ToList(); }
        }

        public IReadOnlyList<string?> Reasons
        {
            get { lock (_entries) return _reasons.ToList(); }
        }

        public IReadOnlyList<LogOwner> Owners
        {
            get { lock (_entries) return _owners.ToList(); }
        }

        public IReadOnlyList<string?> Installers
        {
            get { lock (_entries) return _installers.ToList(); }
        }

        /// <summary>The queue is full: entries are refused, as a recorder that cannot take another does.</summary>
        public bool Full { get; set; }

        public bool Record(string host, int port, NetworkDecision decision, Guid? aiProviderId, string? reason = null, string? installer = null, string? via = null, LogOwner owner = default)
        {
            if (Full) return false;
            lock (_entries)
            {
                _entries.Add((host, port, decision, aiProviderId));
                _reasons.Add(reason);
                _installers.Add(installer);
                _owners.Add(owner);
            }
            return true;
        }
    }

    private sealed class FakeClock : TimeProvider
    {
        private long _timestamp = 1_000_000;

        public override long GetTimestamp() => Volatile.Read(ref _timestamp);

        public void Advance(TimeSpan by)
            => Interlocked.Add(ref _timestamp, (long)(by.TotalSeconds * TimestampFrequency));
    }

    /// <summary>A fake clock that says when the first timer is made on it, so a test moves it only once the code is waiting on it.</summary>
    private sealed class WatchedClock : FakeTimeProvider
    {
        private readonly TaskCompletionSource _timerCreated = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task TimerCreated => _timerCreated.Task;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            _timerCreated.TrySetResult();
            return timer;
        }
    }
}

/// <summary>
/// The recorder is the half of the log that touches the database: it batches
/// what the proxy reports, persists it with the hostname intact, and announces
/// each entry.
/// </summary>
public sealed class NetworkLogRecorderTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Persists_each_destination_with_its_hostname_and_announces_it()
    {
        var services = new ServiceCollection();
        services.AddSingleton<INetworkPolicyStore>(_db.Network);
        using var provider = services.BuildServiceProvider();
        var notifier = new RecordingNotifier();
        var recorder = new NetworkLogRecorder(provider.GetRequiredService<IServiceScopeFactory>(), notifier, NullLogger<NetworkLogRecorder>.Instance);
        var providerId = Guid.NewGuid();

        await recorder.StartAsync(CancellationToken.None);
        recorder.Record("api.anthropic.com", 443, NetworkDecision.Allowed, providerId);
        recorder.Record("evil.example", 80, NetworkDecision.Blocked, null);

        await notifier.TwoAppended.Task.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);
        await recorder.StopAsync(CancellationToken.None);

        var log = (await _db.Network.GetLogPageAsync(new NetworkLogQuery(10), TestContext.Current.CancellationToken)).Entries;
        Assert.Equal(2, log.Count);
        var anthropic = Assert.Single(log, l => l.Host == "api.anthropic.com");
        Assert.Equal(443, anthropic.Port);
        Assert.Equal(NetworkDecision.Allowed, anthropic.Decision);
        Assert.Equal(providerId, anthropic.AiProviderId);
        Assert.Contains(notifier.Appended, e => e.Host == "evil.example" && e.Decision == NetworkDecision.Blocked);
    }

    [Fact]
    public void A_full_queue_keeps_the_earlier_entries_refuses_the_new_ones_and_counts_them()
    {
        var services = new ServiceCollection();
        services.AddSingleton<INetworkPolicyStore>(_db.Network);
        using var provider = services.BuildServiceProvider();
        var log = new ListLogger<NetworkLogRecorder>();
        var recorder = new NetworkLogRecorder(provider.GetRequiredService<IServiceScopeFactory>(), new RecordingNotifier(), log);

        var accepted = 0;
        while (recorder.Record("first.example", 443, NetworkDecision.Blocked, null)) accepted++;
        Assert.True(accepted > 0);
        Assert.False(recorder.Record("later.example", 443, NetworkDecision.Allowed, null));
        Assert.False(recorder.Record("later.example", 443, NetworkDecision.Blocked, null));

        recorder.ReportDropped();
        recorder.ReportDropped();

        var warning = Assert.Single(log.Messages);
        Assert.Contains("3 connection entries", warning);
    }

    private sealed class ListLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        public List<string> Messages { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }

    private sealed class RecordingNotifier : INetworkNotifier
    {
        public List<NetworkLogEntry> Appended { get; } = new();
        public TaskCompletionSource TwoAppended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task PolicyChangedAsync() => Task.CompletedTask;

        public Task LogEntryAppendedAsync(NetworkLogEntry entry)
        {
            lock (Appended)
            {
                Appended.Add(entry);
                if (Appended.Count >= 2) TwoAppended.TrySetResult();
            }
            return Task.CompletedTask;
        }

        public Task LogClearedAsync() => Task.CompletedTask;
    }
}

/// <summary>
/// The cache must never publish lists that an edit has already replaced. The
/// race: a load starts, the operator's edit commits and invalidates, the load
/// finishes with the pre-edit rows. Kept, those rows would judge the next second
/// of connections and — worse — the tunnel re-check the edit triggered.
/// </summary>
public sealed class EgressPolicyInvalidationTests
{
    [Fact]
    public async Task A_load_overtaken_by_an_edit_is_discarded_and_redone()
    {
        var store = new GatedStore();
        var services = new ServiceCollection();
        services.AddSingleton<INetworkPolicyStore>(store);
        services.AddSingleton<IAppSettingStore>(new FixedSettings("blacklist"));
        using var provider = services.BuildServiceProvider();
        var policy = new EgressPolicy(provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);

        store.Entries = new[] { Entry("old.example") };
        var firstLoad = policy.GetAsync(TestContext.Current.CancellationToken).AsTask();
        await store.Started.Task.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);

        // The edit lands while the first read is still in flight.
        store.Entries = new[] { Entry("new.example") };
        policy.Invalidate();
        store.Release();

        var snapshot = await firstLoad.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);

        Assert.Equal("new.example", Assert.Single(snapshot.Entries).Host);
        Assert.Equal(2, store.Reads);
        Assert.Equal(NetworkDecision.Blocked, snapshot.Decide("new.example", null));
        Assert.Equal("new.example", Assert.Single((await policy.GetAsync(TestContext.Current.CancellationToken)).Entries).Host);
        Assert.Equal(2, store.Reads);
    }

    [Theory]
    [InlineData("allow")]
    [InlineData("")]
    public async Task A_stored_mode_nobody_can_parse_is_judged_as_monitor_not_as_the_open_off(string stored)
    {
        var store = new GatedStore();
        store.Release();
        var services = new ServiceCollection();
        services.AddSingleton<INetworkPolicyStore>(store);
        services.AddSingleton<IAppSettingStore>(new FixedSettings(stored));
        using var provider = services.BuildServiceProvider();
        var policy = new EgressPolicy(provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);

        var snapshot = await policy.GetAsync(TestContext.Current.CancellationToken);

        Assert.Equal(NetworkMode.Monitor, snapshot.Mode);
    }

    private static NetworkPolicyEntry Entry(string host)
        => new() { Id = Guid.NewGuid(), Host = host, ListKind = NetworkListKind.Blacklist };

    /// <summary>Returns the entries as they were when the read began; the first read blocks until released.</summary>
    private sealed class GatedStore : INetworkPolicyStore
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reads;

        public IReadOnlyList<NetworkPolicyEntry> Entries { get; set; } = Array.Empty<NetworkPolicyEntry>();
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Reads => Volatile.Read(ref _reads);

        public void Release() => _gate.TrySetResult();

        public Task<NetworkPolicyEntry?> UpdateEntryAsync(Guid id, string host, NetworkListKind kind, Guid? aiProviderId, CancellationToken ct = default, bool installers = false)
            => throw new NotSupportedException();

        public async Task<IReadOnlyList<NetworkPolicyEntry>> GetEntriesAsync(CancellationToken ct = default)
        {
            var seen = Entries;
            if (Interlocked.Increment(ref _reads) == 1)
            {
                Started.TrySetResult();
                await _gate.Task.WaitAsync(ct);
            }
            return seen;
        }

        public Task<NetworkPolicyEntry?> GetEntryAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<NetworkPolicyEntry?> FindEntryAsync(NetworkListKind kind, string host, Guid? aiProviderId, CancellationToken ct = default, bool installers = false) => throw new NotSupportedException();
        public Task AddEntryAsync(NetworkPolicyEntry entry, CancellationToken ct = default) => throw new NotSupportedException();
        public Task AddEntriesAsync(IReadOnlyList<NetworkPolicyEntry> entries, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> DeleteEntryAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<NetworkLogPage> GetLogPageAsync(NetworkLogQuery query, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<NetworkLogEntry?> GetLogEntryAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<NetworkLogDestination>> GetLogDestinationsAsync(Guid? aiProviderId, bool installers, DateTime since, CancellationToken ct = default) => throw new NotSupportedException();
        public Task AppendLogAsync(IReadOnlyList<NetworkLogEntry> entries, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> ClearLogAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> DeleteLogOlderThanAsync(DateTime cutoff, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FixedSettings : IAppSettingStore
    {
        private readonly string _mode;
        public FixedSettings(string mode) { _mode = mode; }

        public Task<AppSetting?> GetByKeyAsync(string key, CancellationToken ct = default)
            => Task.FromResult<AppSetting?>(key == AppSettingKeys.NetworkMode ? new AppSetting { Key = key, Value = _mode } : null);
        public Task<IReadOnlyList<AppSetting>> GetAllAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task UpsertAsync(string key, string value, CancellationToken ct = default) => throw new NotSupportedException();
    }
}

public sealed class EgressProxyParseTests
{
    private static ArraySegment<byte> Head(string text) => new(Encoding.ASCII.GetBytes(text));

    private static string Forwarded(string request)
        => Encoding.ASCII.GetString(EgressProxy.ParseRequest(Head(request))!.ForwardedHead);

    [Fact]
    public void An_absolute_form_request_without_Host_gets_one_from_its_target()
    {
        var head = Forwarded("GET http://api.example.com:8080/v1/things?x=1 HTTP/1.1\r\nAccept: */*\r\n\r\n");

        Assert.StartsWith("GET /v1/things?x=1 HTTP/1.1\r\nHost: api.example.com:8080\r\n", head);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(head, "(?m)^Host: "));
        Assert.EndsWith("Connection: close\r\n\r\n", head);
    }

    [Theory]
    [InlineData("PUT /api/v1/logging/level HTTP/1.1\nHost: ild\nContent-Length: 0\n\nGET / HTTP/1.1\r\nHost: wi-1.preview.ild\r\n\r\n")]
    [InlineData("GET http://api.example.com/ HTTP/1.1\r\nX-A: b\nHost: other.example\r\n\r\n")]
    [InlineData("GET http://api.example.com/ HTTP/1.1\r\nX-A: b\rc\r\n\r\n")]
    [InlineData("GET http://api.example.com/ HTTP/1.1\r\nX-A: b\0c\r\n\r\n")]
    [InlineData("GET http://api.example.com/ HTTP/1.1 extra\r\n\r\n")]
    [InlineData("GET http://api.example.com/ HTTP/2.0\r\n\r\n")]
    [InlineData("G=T http://api.example.com/ HTTP/1.1\r\n\r\n")]
    [InlineData("GET http://api.example.com/ HTTP/1.1\r\nTransfer-Encoding : chunked\r\n\r\n")]
    [InlineData("GET http://api.example.com/ HTTP/1.1\r\nX-A: b\r\n folded: value\r\n\r\n")]
    [InlineData("GET http://api.example.com/ HTTP/1.1\r\nno colon here\r\n\r\n")]
    public void A_head_another_server_could_read_differently_is_refused(string request)
    {
        Assert.Null(EgressProxy.ParseRequest(Head(request)));
    }

    [Fact]
    public void A_default_port_target_yields_a_bare_Host()
    {
        Assert.Contains("\r\nHost: api.example.com\r\n", Forwarded("GET http://api.example.com/ HTTP/1.1\r\n\r\n"));
    }

    [Fact]
    public void A_Host_that_names_another_host_than_the_target_is_replaced_by_the_targets()
    {
        var head = Forwarded("GET http://api.example.com:8080/x HTTP/1.1\r\nHost: admin.internal\r\n\r\n");

        Assert.StartsWith("GET /x HTTP/1.1\r\nHost: api.example.com:8080\r\n", head);
        Assert.DoesNotContain("admin.internal", head);
    }

    [Theory]
    [InlineData(".example.com", true)]
    [InlineData("*.com", true)]
    [InlineData("*", true)]
    [InlineData("example.com", false)]
    [InlineData("a.example.com", false)]
    public void Only_a_host_written_as_a_pattern_is_a_pattern(string host, bool pattern)
        => Assert.Equal(pattern, EgressRules.LooksLikePattern(host));

    [Fact]
    public void A_client_supplied_Host_is_kept_and_not_doubled()
    {
        var head = Forwarded("GET http://api.example.com/ HTTP/1.1\r\nHost: api.example.com\r\nProxy-Connection: keep-alive\r\n\r\n");

        Assert.Single(System.Text.RegularExpressions.Regex.Matches(head, "(?m)^Host: "));
        Assert.DoesNotContain("Proxy-Connection", head);
    }

    [Fact]
    public void Proxy_credentials_are_read_and_never_forwarded()
    {
        var id = Guid.NewGuid();
        var request = EgressProxy.ParseRequest(Head($"GET http://api.example.com/ HTTP/1.1\r\nProxy-Authorization: {EgressProxyTests.Header(new LaunchScope(Provider: id))}\r\n\r\n"))!;

        // The parse only carries the credential; the scope is read from it once the proxy has verified it.
        Assert.Null(request.AiProviderId);
        Assert.True(EgressProxyTests.Creds.TryRead(request.Credential, out var scope));
        Assert.Equal(id, scope.Provider);
        Assert.DoesNotContain("Proxy-Authorization", Encoding.ASCII.GetString(request.ForwardedHead));
    }
}
