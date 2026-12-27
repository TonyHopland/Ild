using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Local;
using Porta.Pty;

namespace ILD.Api.Services;

/// <summary>
/// Wire-protocol bridge between an HTTP WebSocket and a PTY-attached child
/// process. Callers supply the prepared <see cref="PtyOptions"/> (binary, cwd,
/// initial size, env) and own any setup/teardown around that — this helper
/// handles spawn, bidirectional byte pumping, resize control frames, and
/// graceful close.
///
/// Protocol:
///   Server -> client : binary frames, raw PTY output (UTF-8 + ANSI escapes).
///   Client -> server : binary frames = raw keystrokes piped to PTY input.
///                      text frames   = JSON control messages, currently
///                                      {"type":"resize","cols":N,"rows":M}.
/// </summary>
public static class PtyWebSocketBridge
{
    private const int ReadBufferSize = 8 * 1024;
    private static readonly TimeSpan ExitEventWait = TimeSpan.FromSeconds(10);

    /// <param name="reportExit">
    /// When the child ends on its own, follow its output with a line giving its exit
    /// code before closing, so a CLI that rejects its arguments and exits at once
    /// leaves something to read.
    /// </param>
    /// <param name="onOutput">Called with each chunk the child writes, before it is sent on.</param>
    /// <param name="timeProvider">Clock for the bounded teardown waits; <see cref="TimeProvider.System"/> when null.</param>
    /// <param name="spawn">Starts the child; <paramref name="host"/>'s terminal when null.</param>
    /// <param name="host">Where the terminal opens; the local run host when null.</param>
    /// <param name="networkMode">The network mode <paramref name="host"/>'s terminal is opened under.</param>
    /// <param name="exitHint">What to add to the exit code line, for a code that has something to say.</param>
    public static async Task RunAsync(
        WebSocket socket,
        PtyOptions options,
        ILogger logger,
        CancellationToken cancellationToken,
        bool reportExit = false,
        TimeProvider? timeProvider = null,
        Func<PtyOptions, CancellationToken, Task<IPtyConnection>>? spawn = null,
        Action<ReadOnlySpan<byte>>? onOutput = null,
        IRunTerminals? host = null,
        ILD.Data.Enums.NetworkMode networkMode = ILD.Data.Enums.NetworkMode.Monitor,
        Func<int, string?>? exitHint = null)
    {
        var clock = timeProvider ?? TimeProvider.System;
        IPtyConnection? pty = null;
        try
        {
            try
            {
                pty = spawn is not null
                    ? await spawn(options, cancellationToken)
                    : await (host ?? LocalRunHost.Shared).OpenTerminalAsync(options, networkMode, cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to spawn PTY ({App}) in {Cwd}", options.App, options.Cwd);
                await SendErrorAndCloseAsync(
                    socket,
                    $"Failed to start '{options.App}': {ex.Message}",
                    cancellationToken);
                return;
            }

            // Signals the PTY->socket pump that the child is gone. Deliberately
            // NOT linked to the WebSocket Send/Receive calls: cancelling an
            // in-flight WebSocket op *aborts* the socket, which strips the close
            // frame and surfaces to the browser as an abnormal 1006 close. The
            // only token the socket ops observe is the request-abort token,
            // which fires only when the client/connection is genuinely gone.
            using var ptyExited = new CancellationTokenSource();
            int? exitCode = null;
            pty.ProcessExited += (_, e) =>
            {
                exitCode = e.ExitCode;
                try { ptyExited.Cancel(); } catch { }
            };
            // Porta.Pty raises ProcessExited once, from a watcher thread started at
            // spawn, so a child that exits at once can be gone before the handler
            // above is attached. Its exit code is set before WaitForExit reports it.
            if (pty.WaitForExit(0))
            {
                exitCode = pty.ExitCode;
                ptyExited.Cancel();
            }

            // A WebSocket takes one send at a time, and the output pump can still be
            // sending when a notice or the close frame goes out, so every send on
            // the socket takes this. Not disposed: a pump that outlives the bounded
            // waits below may still release it.
            var sendLock = new SemaphoreSlim(1, 1);
            var ptyToSocket = PumpPtyToSocketAsync(pty, socket, sendLock, cancellationToken, onOutput);
            var socketToPty = PumpSocketToPtyAsync(socket, pty, cancellationToken);
            var childExited = AwaitCancellationAsync(ptyExited.Token);

            // Wake teardown the moment the child exits, even if the PTY reader is
            // slow to surface EOF. This waits on the token only — it never
            // touches the socket, so unlike the old linked-token cancel it can't
            // abort it.
            await Task.WhenAny(ptyToSocket, socketToPty, childExited);

            // The child ended on its own: let the pump forward what it wrote last
            // before the close frame below makes the pump stop sending. Bounded, as
            // a grandchild holding the PTY open would keep EOF away.
            if (!socketToPty.IsCompleted && !cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await Task.WhenAny(
                        Task.WhenAll(ptyToSocket, childExited),
                        Task.Delay(TimeSpan.FromSeconds(3), clock, cancellationToken));
                }
                catch { }

                // The output ending means the child closed its side of the PTY, so its
                // exit is due, but Porta.Pty reports it from a separate waitpid thread
                // that can lag well behind. Bounded only against an event that never
                // comes; a client that leaves meanwhile ends the wait.
                if (reportExit && !childExited.IsCompleted && ptyToSocket is { IsCompletedSuccessfully: true, Result: true })
                {
                    using var exitWait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    await Task.WhenAny(childExited, socketToPty, Task.Delay(ExitEventWait, clock, exitWait.Token));
                    exitWait.Cancel();
                }

                if (reportExit && childExited.IsCompleted && exitCode is { } code)
                {
                    var said = exitHint?.Invoke(code) is { } hint
                        ? $"The CLI exited with code {code}. {hint}"
                        : $"The CLI exited with code {code}.";
                    await SendExclusivelyAsync(
                        sendLock, () => SendNoticeAsync(socket, said, cancellationToken), cancellationToken);
                }
            }

            // Send the close frame BEFORE killing the child or tearing anything
            // down, while the socket is still in a closable state, so the client
            // sees a clean 1000 close instead of a 1006 drop. CloseOutputAsync
            // only sends — it doesn't read — so it never races the receive pump
            // that drains the client's close reply.
            await SendExclusivelyAsync(sendLock, async () =>
            {
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "session ended", cancellationToken);
            }, cancellationToken);

            // The PTY reader stream on Unix doesn't observe the cancellation
            // token, so kill the child to unblock ReadAsync before draining.
            try { pty.Kill(); } catch { }

            // Bounded for the same reason as the socket drain below: the Kill()
            // above is the ONLY thing that can unblock a PTY ReadAsync that
            // ignores the token, and its failure is deliberately swallowed. When
            // the kill doesn't take, an unbounded await here never returns —
            // observed hanging a full test run indefinitely with the child still
            // parked on its pty. The finally block below kills and disposes
            // again, so giving up early costs nothing.
            try { await Task.WhenAny(ptyToSocket, Task.Delay(TimeSpan.FromSeconds(3), clock, cancellationToken)); } catch { }
            // Bounded wait: once CloseOutputAsync has sent our close frame the
            // client already shows a clean close, so don't block teardown if it
            // never sends its close reply back.
            try { await Task.WhenAny(socketToPty, Task.Delay(TimeSpan.FromSeconds(3), clock, cancellationToken)); } catch { }
        }
        finally
        {
            if (pty is not null)
            {
                try { pty.Kill(); } catch { }
                try { pty.Dispose(); } catch { }
            }
        }
    }

    public static async Task SendErrorAndCloseAsync(WebSocket socket, string message, CancellationToken ct)
    {
        await SendNoticeAsync(socket, message, ct);
        await CloseSocketAsync(socket, WebSocketCloseStatus.InternalServerError, message, ct);
    }

    /// <summary>
    /// Turns a terminal down with its reason, on a socket that was accepted only to say it. A request refused before
    /// the upgrade reaches the browser as nothing but a failed connection, so the reason goes in the close frame,
    /// which the terminal panel shows, and as a line of output.
    /// </summary>
    public static async Task RefuseAsync(WebSocket socket, string reason, CancellationToken ct)
    {
        await SendNoticeAsync(socket, reason, ct);
        await CloseSocketAsync(socket, WebSocketCloseStatus.PolicyViolation, reason, ct);
    }

    /// <summary>
    /// A close frame's reason may hold at most 123 bytes of UTF-8, and a longer one makes the close throw, which would
    /// leave the socket to be dropped instead. Cut at a character boundary.
    /// </summary>
    internal static string CloseDescription(string description)
    {
        const int MaxBytes = 123;
        if (Encoding.UTF8.GetByteCount(description) <= MaxBytes) return description;
        var cut = description;
        while (Encoding.UTF8.GetByteCount(cut + "…") > MaxBytes) cut = cut[..^1];
        if (cut.Length > 0 && char.IsHighSurrogate(cut[^1])) cut = cut[..^1];
        return cut + "…";
    }

    /// <summary>
    /// Show ILD's own <paramref name="message"/> as a line of terminal output. Never
    /// throws; a socket that is no longer open gets nothing. Must not overlap a
    /// running <see cref="RunAsync"/>'s output pump.
    /// </summary>
    public static async Task SendNoticeAsync(WebSocket socket, string message, CancellationToken ct)
    {
        try
        {
            var payload = Encoding.UTF8.GetBytes($"[ild] {message}\r\n");
            if (socket.State == WebSocketState.Open)
            {
                await socket.SendAsync(payload, WebSocketMessageType.Binary, endOfMessage: true, ct);
            }
        }
        catch { }
    }

    /// <summary>
    /// Completes when <paramref name="token"/> is cancelled, without throwing.
    /// Lets <see cref="Task.WhenAny(Task[])"/> react to child-process exit
    /// without cancelling (and thereby aborting) the live WebSocket.
    /// </summary>
    private static Task AwaitCancellationAsync(CancellationToken token)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        token.Register(static s => ((TaskCompletionSource)s!).TrySetResult(), tcs);
        return tcs.Task;
    }

    /// <summary>Run <paramref name="send"/> holding <paramref name="sendLock"/>. Never throws.</summary>
    private static async Task SendExclusivelyAsync(SemaphoreSlim sendLock, Func<Task> send, CancellationToken ct)
    {
        try { await sendLock.WaitAsync(ct); }
        catch (OperationCanceledException) { return; }
        try { await send(); }
        catch { }
        finally { sendLock.Release(); }
    }

    /// <returns>Whether the pump ended because the PTY output came to its end.</returns>
    private static async Task<bool> PumpPtyToSocketAsync(
        IPtyConnection pty, WebSocket socket, SemaphoreSlim sendLock, CancellationToken requestCt, Action<ReadOnlySpan<byte>>? onOutput = null)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(ReadBufferSize);
        try
        {
            while (!requestCt.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                int read;
                try
                {
                    read = await pty.ReaderStream.ReadAsync(buffer.AsMemory(0, ReadBufferSize), requestCt);
                }
                catch (OperationCanceledException) { break; }
                // The end of the output on Linux: once the child side is closed, a
                // read of the PTY fails with EIO instead of returning 0.
                catch (IOException) { return true; }
                // EOF: the child exited and its output is drained. On Unix the
                // reader doesn't observe a token, so the end of the output (not
                // ptyExited) is the real signal that ends the pump.
                if (read <= 0) return true;
                onOutput?.Invoke(buffer.AsSpan(0, read));

                try
                {
                    await sendLock.WaitAsync(requestCt);
                    try
                    {
                        if (socket.State != WebSocketState.Open) break;
                        await socket.SendAsync(
                            new ArraySegment<byte>(buffer, 0, read),
                            WebSocketMessageType.Binary,
                            endOfMessage: true,
                            cancellationToken: requestCt);
                    }
                    finally
                    {
                        sendLock.Release();
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (WebSocketException) { break; }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        return false;
    }

    private static async Task PumpSocketToPtyAsync(WebSocket socket, IPtyConnection pty, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(ReadBufferSize);
        try
        {
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    try
                    {
                        result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, 0, ReadBufferSize), ct);
                    }
                    catch (OperationCanceledException) { return; }
                    catch (WebSocketException) { return; }

                    if (result.MessageType == WebSocketMessageType.Close) return;
                    ms.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (ms.Length == 0) continue;
                var payload = ms.ToArray();

                if (result.MessageType == WebSocketMessageType.Text)
                {
                    HandleControlMessage(payload, pty);
                }
                else
                {
                    await pty.WriterStream.WriteAsync(payload, 0, payload.Length, ct);
                    await pty.WriterStream.FlushAsync(ct);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void HandleControlMessage(byte[] payload, IPtyConnection pty)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            if (!doc.RootElement.TryGetProperty("type", out var typeProp)
                || typeProp.ValueKind != JsonValueKind.String) return;

            if (string.Equals(typeProp.GetString(), "resize", StringComparison.OrdinalIgnoreCase)
                && doc.RootElement.TryGetProperty("cols", out var colsProp)
                && doc.RootElement.TryGetProperty("rows", out var rowsProp)
                && colsProp.TryGetInt32(out var cols)
                && rowsProp.TryGetInt32(out var rows))
            {
                pty.Resize(Math.Clamp(cols, 20, 500), Math.Clamp(rows, 5, 200));
            }
        }
        catch
        {
            // Ignore malformed control frames.
        }
    }

    private static async Task CloseSocketAsync(WebSocket socket, WebSocketCloseStatus status, string description, CancellationToken ct)
    {
        if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            try
            {
                await socket.CloseAsync(status, CloseDescription(description), ct);
            }
            catch { }
        }
    }
}
