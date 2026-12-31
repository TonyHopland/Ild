using System.Net.Http.Headers;
using ILD.Api.Configuration;
using ILD.Core.Services.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using Serilog.AspNetCore;

namespace ILD.Tests.Integration;

public sealed class ClientGoneRequestLoggingTests : IClassFixture<ClientGoneRequestLoggingTests.Host>
{
    private readonly Host _host;

    public ClientGoneRequestLoggingTests(Host host) => _host = host;

    [Fact]
    public async Task Cancellation_after_the_client_left_is_one_debug_line()
    {
        var line = await RequestLineAsync(clientLeaves: true, new OperationCanceledException());

        Assert.Equal("Debug", line.Level);
        Assert.Contains("responded 499", line.Message);
        Assert.Null(line.Detail);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Cancellation_that_is_not_the_clients_stays_an_error(bool clientLeaves, bool timedOut)
    {
        var thrown = new OperationCanceledException("cancelled", timedOut ? new TimeoutException() : null);

        var line = await RequestLineAsync(clientLeaves, thrown);

        Assert.Equal("Error", line.Level);
        Assert.NotNull(line.Detail);
    }

    private async Task<ILD.Data.DTOs.SignalRPayloads.LogEntryPayload> RequestLineAsync(bool clientLeaves, Exception thrown)
    {
        _host.Storage.ClientLeaves = clientLeaves;
        _host.Storage.Thrown = thrown;
        var client = _host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await _host.GetAdminTokenAsync());
        var before = _host.RequestLog.Entries(1).Select(e => e.Id).SingleOrDefault();

        await Record.ExceptionAsync(() => client.GetAsync("/api/v1/storage"));

        return Assert.Single(_host.RequestLog.Entries(10), e => e.Id > before && e.Message.Contains("/api/v1/storage"));
    }

    public sealed class Host : ApiFactory
    {
        public Host() : this(new FailingStorage(), new LogEntryBuffer()) { }

        private Host(FailingStorage storage, LogEntryBuffer requestLog) : base(configureServices: services =>
        {
            services.AddHttpContextAccessor();
            services.AddScoped<IStorageService>(provider =>
            {
                storage.Accessor = provider.GetRequiredService<IHttpContextAccessor>();
                return storage;
            });
            // The request log otherwise goes to the static logger, which belongs to whichever test host started last.
            services.Configure<RequestLoggingOptions>(options =>
                options.Logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(requestLog).CreateLogger());
        })
        {
            Storage = storage;
            RequestLog = requestLog;
        }

        internal FailingStorage Storage { get; }
        public LogEntryBuffer RequestLog { get; }
    }

    internal sealed class FailingStorage : IStorageService
    {
        public IHttpContextAccessor? Accessor { get; set; }
        public bool ClientLeaves { get; set; }
        public Exception Thrown { get; set; } = new OperationCanceledException();

        public Task<StorageOverview> GetOverviewAsync(CancellationToken ct = default)
        {
            if (ClientLeaves)
                Accessor!.HttpContext!.RequestAborted = new CancellationToken(canceled: true);
            throw Thrown;
        }
    }
}
