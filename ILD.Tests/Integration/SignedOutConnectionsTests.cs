using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using ILD.Data;
using ILD.Data.Entities;
using ILD.Data.Enums;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Tests.Integration;

public sealed class SignedOutConnectionsTests(SignedOutConnectionsTests.Host factory) : IClassFixture<SignedOutConnectionsTests.Host>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("api/v1/auth/logout", false)]
    [InlineData("api/v1/auth/sessions/revoke-others", true)]
    [InlineData("api/v1/auth/sessions/{0}", true)]
    public async Task Signing_a_session_out_closes_its_connections_and_no_other(string signOut, bool byTheOther)
    {
        var leaving = await factory.CreateAuthenticatedClientAsync();
        var staying = await factory.CreateAuthenticatedClientAsync();
        var runId = await SeedRunAsync();
        using var hub = await HubAsync(leaving);
        using var terminal = await SocketAsync(leaving, $"api/v1/loopruns/{runId}/terminal");
        // The accepted terminal still reads the database, and the tests share one SQLite connection: open nothing until it answers.
        await AnswersAsync(terminal);
        using var kept = await HubAsync(staying);
        var hubClosed = ClosedAsync(hub);
        var terminalClosed = ClosedAsync(terminal);
        var keptClosed = ClosedAsync(kept);

        var sessions = await leaving.GetFromJsonAsync<JsonElement>("api/v1/auth/sessions", Ct);
        var id = sessions.EnumerateArray().Single(s => s.GetProperty("isCurrent").GetBoolean()).GetProperty("id").GetString();
        using var request = new HttpRequestMessage(signOut.EndsWith("{0}") ? HttpMethod.Delete : HttpMethod.Post, string.Format(signOut, id));
        (await (byTheOther ? staying : leaving).SendAsync(request, Ct)).EnsureSuccessStatusCode();

        await Task.WhenAll(hubClosed, terminalClosed).WaitAsync(TestLimits.Wait, Ct);
        Assert.False(keptClosed.IsCompleted);
    }

    private async Task<Guid> SeedRunAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = $"template-{Guid.NewGuid():N}" };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1 };
        var run = new LoopRun
        {
            Id = Guid.NewGuid(),
            WorkItemId = Guid.NewGuid().ToString(),
            LoopTemplateVersionId = version.Id,
            Status = LoopRunStatus.WaitingHuman,
            WorktreePath = factory.DataRoot,
        };
        db.AddRange(template, version, run);
        await db.SaveChangesAsync(Ct);
        return run.Id;
    }

    private async Task<WebSocket> SocketAsync(HttpClient session, string path)
    {
        var uri = new UriBuilder(new Uri(session.BaseAddress!, path)) { Scheme = "ws", Query = $"access_token={session.DefaultRequestHeaders.Authorization!.Parameter}" }.Uri;
        var socket = new ClientWebSocket();
        await socket.ConnectAsync(uri, Ct);
        return socket;
    }

    private async Task<WebSocket> HubAsync(HttpClient session)
    {
        var socket = await SocketAsync(session, "hubs/chat");
        await socket.SendAsync(Encoding.UTF8.GetBytes("{\"protocol\":\"json\",\"version\":1}\u001e"), WebSocketMessageType.Text, true, Ct);
        await socket.ReceiveAsync(new byte[1024], Ct);
        return socket;
    }

    // A refused terminal, or one whose shell did not start, closes by itself and would pass for one the sign-out closed.
    private static async Task AnswersAsync(WebSocket terminal)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TestLimits.Wait);
        await terminal.SendAsync(Encoding.UTF8.GetBytes("echo shell-$((40+2))\n"), WebSocketMessageType.Binary, true, limit.Token);
        var output = new StringBuilder();
        var buffer = new byte[4096];
        while (!output.ToString().Contains("shell-42"))
        {
            var received = await terminal.ReceiveAsync(buffer, limit.Token);
            Assert.True(received.MessageType != WebSocketMessageType.Close, $"The terminal closed: {output}");
            output.Append(Encoding.UTF8.GetString(buffer, 0, received.Count));
        }
    }

    private static async Task ClosedAsync(WebSocket socket)
    {
        var buffer = new byte[4096];
        try
        {
            while ((await socket.ReceiveAsync(buffer, Ct)).MessageType != WebSocketMessageType.Close) { }
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException && !Ct.IsCancellationRequested) { }
    }

    // A real listener: the in-memory test server's abort leaves an upgraded socket open.
    public sealed class Host : ApiFactory
    {
        public Host() => UseKestrel(0);
    }
}
