using System.Diagnostics;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Remote;
using Microsoft.Extensions.Logging;
using Moq;

namespace ILD.Tests;

/// <summary>The background write of default permissions: one call per batch, a logged failure, and no retry on every read.</summary>
public sealed class WorkItemDefaultsWriterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly WorkItemServerOptions Opts = new() { BaseUrl = "https://example", ApiKey = "k" };
    private static readonly WorkItemActor Actor = WorkItemActor.System("ild", "default permissions");

    private static IReadOnlyList<RemoteIldDefault> Items(int from, int count)
        => Enumerable.Range(from, count).Select(i => new RemoteIldDefault($"w{i}", new RemoteIldBlock { Version = 1 })).ToList();

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static Mock<IWorkItemServerClient> Server(Exception? fails = null)
    {
        var server = new Mock<IWorkItemServerClient>();
        var setup = server.Setup(s => s.WriteIldDefaultsAsync(It.IsAny<WorkItemServerOptions>(), It.IsAny<IReadOnlyList<RemoteIldDefault>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()));
        if (fails is not null) setup.ThrowsAsync(fails); else setup.ReturnsAsync(0);
        return server;
    }

    [Fact]
    public async Task More_than_a_batch_goes_in_batches_and_an_item_queued_twice_is_sent_once()
    {
        var server = Server();
        var writer = new WorkItemDefaultsWriter(server.Object, Mock.Of<ILogger<WorkItemDefaultsWriter>>());

        writer.Enqueue(Opts, Actor, Items(0, 250));
        writer.Enqueue(Opts, Actor, Items(0, 250));
        await writer.FlushAsync(Ct);

        server.Verify(s => s.WriteIldDefaultsAsync(Opts, It.Is<IReadOnlyList<RemoteIldDefault>>(l => l.Count == 200), Actor, It.IsAny<CancellationToken>()), Times.Once);
        server.Verify(s => s.WriteIldDefaultsAsync(Opts, It.Is<IReadOnlyList<RemoteIldDefault>>(l => l.Count == 50), Actor, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task An_answer_that_is_not_JSON_or_is_empty_is_a_logged_failure_and_does_not_leave_the_writer()
    {
        foreach (Exception fails in new Exception[] { new System.Text.Json.JsonException("bad"), new InvalidOperationException("empty") })
        {
            var logger = new Mock<ILogger<WorkItemDefaultsWriter>>();
            var writer = new WorkItemDefaultsWriter(Server(fails).Object, logger.Object);

            writer.Enqueue(Opts, Actor, Items(0, 2));
            await writer.FlushAsync(Ct);

            logger.Verify(l => l.Log(LogLevel.Warning, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), fails, It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
        }
    }

    [Fact]
    public async Task A_failed_write_is_logged_and_not_tried_again_until_the_backoff_has_passed()
    {
        var server = Server(new HttpRequestException("down"));
        var logger = new Mock<ILogger<WorkItemDefaultsWriter>>();
        var clock = new Clock(DateTimeOffset.UtcNow);
        var writer = new WorkItemDefaultsWriter(server.Object, logger.Object, clock);

        writer.Enqueue(Opts, Actor, Items(0, 3));
        await writer.FlushAsync(Ct);
        writer.Enqueue(Opts, Actor, Items(0, 3));
        await writer.FlushAsync(Ct);

        logger.Verify(l => l.Log(LogLevel.Warning, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
        server.Verify(s => s.WriteIldDefaultsAsync(It.IsAny<WorkItemServerOptions>(), It.IsAny<IReadOnlyList<RemoteIldDefault>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()), Times.Once);

        clock.Now += WorkItemDefaultsWriter.Backoff + TimeSpan.FromSeconds(1);
        writer.Enqueue(Opts, Actor, Items(0, 3));
        await writer.FlushAsync(Ct);

        server.Verify(s => s.WriteIldDefaultsAsync(It.IsAny<WorkItemServerOptions>(), It.IsAny<IReadOnlyList<RemoteIldDefault>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task Any_other_exception_is_a_logged_failure_with_a_backoff_and_the_hosted_service_keeps_running()
    {
        var server = Server(new NotSupportedException("not json"));
        var logger = new Mock<ILogger<WorkItemDefaultsWriter>>();
        var clock = new Clock(DateTimeOffset.UtcNow);
        var writer = new WorkItemDefaultsWriter(server.Object, logger.Object, clock);
        await writer.StartAsync(Ct);

        writer.Enqueue(Opts, Actor, Items(0, 2));
        for (var waited = Stopwatch.StartNew(); waited.Elapsed < TestLimits.Wait && server.Invocations.Count == 0;) await Task.Delay(50, Ct);
        await Task.Delay(100, Ct);

        Assert.False(writer.ExecuteTask!.IsCompleted);
        logger.Verify(l => l.Log(LogLevel.Warning, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), It.IsAny<NotSupportedException>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);

        clock.Now += WorkItemDefaultsWriter.Backoff + TimeSpan.FromSeconds(1);
        writer.Enqueue(Opts, Actor, Items(0, 2));
        for (var waited = Stopwatch.StartNew(); waited.Elapsed < TestLimits.Wait && server.Invocations.Count < 2;) await Task.Delay(50, Ct);

        Assert.Equal(2, server.Invocations.Count);
        await writer.StopAsync(Ct);
    }
}
