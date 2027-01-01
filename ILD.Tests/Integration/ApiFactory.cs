using ILD.Core.Services.Remote;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Data;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Net.Http.Json;

namespace ILD.Tests.Integration;

/// <summary>
/// Per-instance <see cref="WebApplicationFactory{TEntryPoint}"/> that boots the
/// real ILD API pipeline against an isolated in-memory SQLite database and a
/// per-instance temporary data directory. A test that changes anything host-wide
/// (settings, the clock, the file system root) should `new` one of its own so that state cannot
/// leak into other tests; the rest share one per class through <see cref="SharedApiFactory"/>.
/// </summary>
public class ApiFactory : WebApplicationFactory<Program>
{
    private readonly SqliteConnection _connection;
    private readonly FakeWorkItemServerHarness _serverHarness;
    private readonly string _dataRoot;
    private readonly IReadOnlyDictionary<string, string?> _extraConfiguration;
    private readonly Action<IServiceCollection>? _configureServices;
    private readonly Func<string, string?> _readVariable;

    /// <summary>This host's own data root (<c>App:DataPath</c>), deleted with it.</summary>
    public string DataRoot => _dataRoot;

    public string AdminUsername { get; } = "admin";
    public string AdminPassword { get; } = "ild-int-tests-admin-pw";

    /// <param name="extraConfiguration">
    /// Configuration entries layered over the defaults, for host-level settings the
    /// API reads straight from configuration rather than from the database — e.g.
    /// <c>ILD_PREVIEW_PROXY_BASE</c>. Supplied here rather than as environment
    /// variables so parallel factories cannot see each other's values.
    /// </param>
    /// <param name="configureServices">
    /// Applied last, after the test defaults, so a test can swap in a stub for a
    /// service the pipeline would otherwise reach the real world through.
    /// </param>
    /// <param name="environment">
    /// The deployment variables this host reads in place of the process ones: the
    /// bootstrap credentials (<c>ILD_USERNAME</c>/<c>ILD_INITIAL_PASSWORD</c>, by default
    /// <see cref="AdminUsername"/>/<see cref="AdminPassword"/>) and the attachment
    /// limits, which reach the fake WorkItem server too. A name not given reads as
    /// unset, whatever the test process has.
    /// </param>
    /// <param name="emptyDatabase">
    /// Start on a database with no tables, so the API has to create its own schema,
    /// instead of on a copy of the prebuilt one.
    /// </param>
    public ApiFactory(
        IReadOnlyDictionary<string, string?>? extraConfiguration = null,
        Action<IServiceCollection>? configureServices = null,
        IReadOnlyDictionary<string, string?>? environment = null,
        bool emptyDatabase = false)
    {
        _extraConfiguration = extraConfiguration ?? new Dictionary<string, string?>();
        _configureServices = configureServices;
        var variables = new Dictionary<string, string?>
        {
            [BootstrapCredentials.UsernameVariable] = AdminUsername,
            [BootstrapCredentials.PasswordVariable] = AdminPassword,
        };
        foreach (var (name, value) in environment ?? new Dictionary<string, string?>())
            variables[name] = value;
        _readVariable = name => variables.GetValueOrDefault(name);
        _serverHarness = new FakeWorkItemServerHarness(
            limits: ILD.WorkItemServer.Attachments.AttachmentLimits.FromEnvironment(_readVariable));
        if (emptyDatabase)
        {
            _connection = new SqliteConnection("DataSource=:memory:");
            _connection.Open();
        }
        else
        {
            _connection = SqliteSchemaTemplate<AppDbContext>.OpenCopy(options => new AppDbContext(options));
        }
        SqlitePostgresSemantics.AddUnicodeLower(_connection);
        _dataRoot = Path.Combine(Path.GetTempPath(), "ild-int-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataRoot);
        Environment.SetEnvironmentVariable("ILD_DATA_PATH", null);
        Environment.SetEnvironmentVariable("ILD_WORKTREES_PATH", null);
        Environment.SetEnvironmentVariable("ILD_DB_CONNECTION_STRING", null);
    }

    /// <inheritdoc cref="FakeWorkItemServerHarness.PutFromBeforeClaimsAsync"/>
    public Task PutFromBeforeClaimsAsync(string id, ILD.Core.Services.Remote.RemoteWorkItemStatus status)
        => _serverHarness.PutFromBeforeClaimsAsync(id, status);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");

        // The API decides whether to serve the SPA by looking for a wwwroot next to
        // the entry assembly, but static files and the fallback are then served from
        // the web root, which WebApplicationFactory otherwise resolves against the
        // ILD.Api project directory. In the container both are /app; pointing the web
        // root at the test output makes them agree here too, so the SPA branch of the
        // pipeline is exercised as shipped rather than registered and then 404ing.
        builder.UseWebRoot(Path.Combine(AppContext.BaseDirectory, "wwwroot"));

        // Program reads the data root while it is still building the host, before
        // anything ConfigureAppConfiguration adds is applied; a host setting is
        // there from the start, and stays this host's own.
        builder.UseSetting("Storage:DataRoot", _dataRoot);
        builder.UseSetting("Storage:WorktreesSubdir", "worktrees");

        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Serilog:WriteToConsole"] = "false",
                [ILD.Api.Mcp.ExternalAgentMcp.LoopbackUrlSetting] = "http://localhost",
            });
            config.AddInMemoryCollection(_extraConfiguration);
        });

        builder.ConfigureServices(services =>
        {
            services.AddDataStores();
            services.AddDbContext<AppDbContext>(options => options.UseSqlite(_connection,
                sql => sql.MigrationsAssembly(typeof(AppDbContext).Assembly)).WithPostgresSemantics());

            // The MCP tools call back into the API; here that is this host, in memory, not a listening socket.
            services.AddHttpClient(ILD.Api.Mcp.ExternalAgentMcp.LoopbackClient)
                .ConfigurePrimaryHttpMessageHandler(() => Server.CreateHandler());

            services.RemoveHostedService<ILD.Core.Services.Remote.RemoteWorkItemStartupReconciler>();
            services.RemoveHostedService<ILD.Core.Services.Remote.WorkItemScheduler>();
            services.RemoveHostedService<ILD.Core.Services.Remote.WorkItemClaimKeeper>();
            // Its passes would use the one shared connection beside every request.
            services.RemoveForwardedHostedService<ILD.Core.Services.Implementations.ChatScheduleScheduler>();
            // Its one-second pass reads the database on the one shared connection beside every request; tests that need it run a pass themselves.
            services.RemoveHostedService<ILD.Core.Services.Implementations.ChatWakeUpDispatcher>();
            // Subscribed to the change feed, it opens its own database scope in the middle of whatever request changed an item, on the one shared connection.
            services.RemoveHostedService<ILD.Core.Services.Implementations.ChatFollowRecorder>();
            services.RemoveHostedService<ILD.Core.Services.Implementations.SelectedListSweeper>();
            services.RemoveHostedService<ILD.Core.Services.Implementations.SessionSnapshotMigrationService>();
            services.RemoveHostedService<ILD.Core.Services.Implementations.ClaudeProjectFolderSweeper>();
            // Its startup read of the AI providers runs detached, on the one shared connection, beside the first request.
            services.RemoveForwardedHostedService<ILD.Core.Services.Implementations.ManagedAgentProvisioner>();
            services.ReplaceSingleton(TestClaudeProjectFolders.Under(_dataRoot));
            services.GuardExternalServices();
            services.ReplaceSingleton<IAgentAdapterRegistry>(new FixedAgentAdapterRegistry());
            services.ReplaceSingleton(BootstrapCredentials.FromEnvironment(_readVariable));
            services.ReplaceSingleton(ILD.Core.Services.Attachments.AttachmentLimits.FromEnvironment(_readVariable));

            services.RemoveAll<IWorkItemServerClient>();
            services.RemoveAll<IWorkItemServerOptionsResolver>();
            services.AddSingleton(SerializedCalls<IWorkItemServerClient>.Wrap(_serverHarness.Client));
            services.AddSingleton<IWorkItemServerOptionsResolver>(_serverHarness.Options);

            _configureServices?.Invoke(services);
        });
    }

    protected override void Dispose(bool disposing)
    {
        // Tear the host down first so its service provider, hosted services and
        // any in-flight request scopes (all holding AppDbContexts bound to the
        // shared, single-threaded SQLite connection) are gone before we dispose
        // the connection. Disposing _connection while the host is still alive
        // races SqliteConnection.Dispose against those consumers and throws
        // intermittently under parallel test load.
        base.Dispose(disposing);
        if (disposing)
        {
            // Even with the host torn down first, a hosted service that is still
            // flushing on a background thread can touch the shared connection as
            // it is disposed, so SqliteConnection.Dispose still throws
            // intermittently under parallel test load. The test's assertions have
            // already run by this point, so a teardown-only race must not fail the
            // test — swallow it like the temp-directory cleanup below.
            try { _connection.Dispose(); } catch { }
            _serverHarness.Dispose();
            try { Directory.Delete(_dataRoot, recursive: true); } catch { }
        }
    }

    /// <summary>Logs in as the seeded admin user and returns an HttpClient with the bearer token attached.</summary>
    public async Task<HttpClient> CreateAuthenticatedClientAsync()
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", await LoginAsync(client));
        return client;
    }

    /// <summary>
    /// A session token for the seeded admin, for callers that must place it
    /// somewhere other than the Authorization header — WebSocket and SignalR
    /// handshakes carry it as an <c>access_token</c> query parameter.
    /// </summary>
    public async Task<string> GetAdminTokenAsync() => await LoginAsync(CreateClient());

    private async Task<string> LoginAsync(HttpClient client)
    {
        var login = await client.PostAsJsonAsync("/api/v1/auth/login", new { username = AdminUsername, password = AdminPassword });
        login.EnsureSuccessStatusCode();
        var jsonOptions = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var body = await login.Content.ReadFromJsonAsync<LoginBody>(jsonOptions);
        return body!.Token;
    }

    private sealed record LoginBody(string Token, string Username);

    private sealed class FixedAgentAdapterRegistry : IAgentAdapterRegistry
    {
        public Func<IAgentAdapter> ResolveForProvider(AiProvider provider)
            => throw new InvalidOperationException("Integration tests using ApiFactory should not execute AI adapters.");

        public string[] GetAllSupportedProviderTypes()
            => ["opencode", "pi", "claude-code"];

        // Mirrors what the real adapters declare, so the providers API validates
        // a model, connection fields and extra arguments the same way here as it
        // does in the app.
        public AdapterModelSupport GetModelSupport(string providerType)
            => DeclaredModelSupport.For(providerType);

        public AgentAdapterTraits GetTraits(string? providerType)
            => DeclaredTraits.For(providerType);
    }
}

/// <summary>
/// The default <see cref="ApiFactory"/> as an <c>IClassFixture</c> type, which xunit only accepts
/// with a single public constructor. One host serves every test in the class, so a test there
/// leaves nothing host-wide behind (settings, clock, filesystem root) and reads only its own data.
/// </summary>
public sealed class SharedApiFactory : ApiFactory
{
}
