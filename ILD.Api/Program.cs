using ILD.Core.Services.RunHosts.Local;
using ILD.Data;
using ILD.Data.Entities;
using ILD.Api.Authentication;
using ILD.Api.Configuration;
using ILD.Api.Middleware;
using ILD.Api.Hubs;
using ILD.Api.Mcp;
using Microsoft.EntityFrameworkCore;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Filters;
using Serilog.Formatting.Json;

var initialLogLevel = Enum.TryParse<LogEventLevel>(
    Environment.GetEnvironmentVariable("ILD_LOG_LEVEL"), ignoreCase: true, out var parsedLevel)
        ? parsedLevel
        : LogEventLevel.Information;
var loggingLevelSwitch = new LoggingLevelSwitch(initialLogLevel);
Serilog.ILogger? hostLogger = null;

try
{
    var builder = WebApplication.CreateBuilder(args);

    var logBuffer = new ILD.Api.Configuration.LogEntryBuffer(
        builder.Configuration.GetValue("Serilog:BufferedEntries", ILD.Api.Configuration.LogEntryBuffer.DefaultCapacity));

    builder.Host.UseSerilog((context, _, loggerConfiguration) =>
    {
        loggerConfiguration
            .Enrich.FromLogContext()
            .MinimumLevel.ControlledBy(loggingLevelSwitch)
            // Below Warning, ASP.NET and the YARP forwarder log a request's full address, and with it the access_token
            // a browser puts there for a WebSocket. A level override would also let their warnings past a quieter level.
            .Filter.ByExcluding(logEvent => logEvent.Level < LogEventLevel.Warning
                && (Matching.FromSource("Microsoft.AspNetCore")(logEvent)
                    || Matching.FromSource("Yarp.ReverseProxy")(logEvent)))
            .WriteTo.Sink(logBuffer);

        if (context.Configuration.GetValue("Serilog:WriteToConsole", true))
        {
            loggerConfiguration.WriteTo.Console(new JsonFormatter());
        }
    });

    var dataPath = Environment.GetEnvironmentVariable("ILD_DATA_PATH")
        ?? builder.Configuration["Storage:DataRoot"]
        ?? "data";
    var worktreesSubdir = builder.Configuration["Storage:WorktreesSubdir"] ?? "worktrees";
    var worktreesPath = Environment.GetEnvironmentVariable("ILD_WORKTREES_PATH")
        ?? Path.Combine(dataPath, worktreesSubdir);

    builder.Configuration["App:DataPath"] = dataPath;
    builder.Configuration["App:WorktreesPath"] = worktreesPath;

    if (!Directory.Exists(dataPath))
        Directory.CreateDirectory(dataPath);

    if (!Directory.Exists(worktreesPath))
        Directory.CreateDirectory(worktreesPath);

    // The Copilot CLI only takes an HTTPS endpoint for GitHub, so the model gateway also listens on
    // TLS where runs reach ILD, with a certificate of its own on that listener only (ADR-0031). Port 0 switches it off.
    if (!builder.Environment.IsEnvironment("Testing")
        && ILD.Core.Services.Implementations.ModelGateway.GatewayTlsEndpoint.PortFrom(
            Environment.GetEnvironmentVariable(ILD.Core.Services.Implementations.ModelGateway.GatewayTlsEndpoint.PortVariable)
            ?? builder.Configuration["Gateway:TlsPort"]) is { } gatewayTlsPort)
    {
        // Runs reach ILD at the host of ILD_API_URL (as the run host spells it), so the listener is bound where runs
        // reach ILD, as the egress proxy is, and its certificate names that host.
        var gatewayHostNames = Uri.TryCreate(Environment.GetEnvironmentVariable("ILD_API_URL") ?? builder.Configuration["ILD_API_URL"], UriKind.Absolute, out var gatewayIldUrl)
            ? new[] { gatewayIldUrl.Host, ILD.Core.Services.RunHosts.Isolated.ExecRunHost.RunFacingHost(gatewayIldUrl.Host) }
            : Array.Empty<string>();
        var gatewayBind = ILD.Core.Services.Implementations.Network.EgressProxyOptions.BindAddressFor(
            ILD.Core.Services.RunHosts.RunHostOptions.Detect(name => builder.Configuration[name]));
        var gatewayTls = ILD.Core.Services.Implementations.ModelGateway.GatewayTlsEndpoint.Create(
            gatewayTlsPort,
            Path.Combine(dataPath, "gateway"),
            (name, bytes) =>
            {
                var path = Path.Combine(AgentIsolation.CreateAgentReadDirectory("gateway-ca"), name);
                AgentIsolation.WriteAgentReadableFile(path, bytes);
                return path;
            },
            gatewayHostNames);
        builder.Services.AddSingleton(gatewayTls);
        builder.WebHost.ConfigureKestrel(kestrel => GatewayTlsListener.Configure(kestrel, gatewayTls));
        builder.WebHost.UseUrls(string.Join(';',
            GatewayTlsListener.WebUrls(
                builder.WebHost.GetSetting(Microsoft.AspNetCore.Hosting.WebHostDefaults.ServerUrlsKey),
                builder.WebHost.GetSetting(Microsoft.AspNetCore.Hosting.WebHostDefaults.HttpPortsKey)),
            GatewayTlsListener.Url(gatewayTls, gatewayBind)));
    }

    var connectionString = Environment.GetEnvironmentVariable("ILD_DB_CONNECTION_STRING")
        ?? builder.Configuration["ILD_DB_CONNECTION_STRING"];

    if (connectionString != null && connectionString.Length > 0)
    {
        var pooledConnectionString = NpgsqlPoolDefaults.Apply(connectionString, "ILD.Api", maxPoolSize: 15);
        builder.Services.AddDataLayer(options =>
        {
            options.UseNpgsql(pooledConnectionString, npg => npg.MigrationsHistoryTable("__EFMigrationsHistory", "public"));
        });
        builder.Services.AddScoped<ILD.Data.Backup.IDatabaseArchive>(sp =>
            new ILD.Data.Backup.PostgresDatabaseArchive<AppDbContext>(sp.GetRequiredService<AppDbContext>(), ILD.Data.Backup.ArchiveDatabase.Core));
    }
    // When no connection string is set (e.g. integration tests), skip AddDataLayer
    // so no Npgsql internal services are registered. The test factory substitutes
    // its own DbContext + data stores in ConfigureServices.

    builder.Services.AddIldServices();

    // The run drain happens inside the host stop, so the host must be willing to
    // wait strictly longer than the drain (its own default is 30s regardless of
    // what the drain was configured to take). Configured off the same
    // ShutdownOptions singleton the drain reads, so the two budgets cannot drift.
    builder.Services.AddOptions<HostOptions>()
        .Configure<ILD.Api.Services.ShutdownOptions>((host, shutdown) =>
            host.ShutdownTimeout = shutdown.HostShutdownTimeout);

    // Multipart limits follow the configured per-file attachment maximum rather
    // than a constant of their own. Form limits only bite where a form is read,
    // and the attachment upload is the only one; the request-body cap is raised
    // by that endpoint alone, so no other route sees either.
    builder.Services.AddOptions<Microsoft.AspNetCore.Http.Features.FormOptions>()
        .Configure<ILD.Core.Services.Attachments.AttachmentLimits>((form, attachments) =>
        {
            form.MultipartBodyLengthLimit = attachments.MaxRequestBytes;
            form.MemoryBufferThreshold = (int)Math.Min(attachments.MaxBytesPerFile, int.MaxValue);
        });

    builder.Services.AddSingleton<LoggingLevelSwitch>(loggingLevelSwitch);
    builder.Services.AddSingleton(new ILD.Api.Configuration.StartupLogLevel(initialLogLevel));
    builder.Services.AddSingleton(logBuffer);

    builder.Services.AddControllers(o =>
        {
            o.Filters.Add<ILD.Api.Controllers.AgentTerminalOpenFilter>();
            o.Filters.Add<ILD.Api.Filters.WorkItemClaimFilter>();
        })
        .AddJsonOptions(o =>
        {
            o.JsonSerializerOptions.ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles;
            o.JsonSerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
            // Before the general enum converter: a converter listed here outranks the one named on the enum, and a permission state is "ask" or "allow" ("off" for an actor) and a scope "own", "selected" or "all".
            o.JsonSerializerOptions.Converters.Add(new ILD.Core.Services.Remote.RemoteWorkItemPermissionStateConverter());
            o.JsonSerializerOptions.Converters.Add(new ILD.Data.Enums.WorkItemPermissionStateConverter());
            o.JsonSerializerOptions.Converters.Add(new ILD.Data.Enums.ActorPermissionStateConverter());
            o.JsonSerializerOptions.Converters.Add(new ILD.Data.Enums.ActorScopeConverter());
            o.JsonSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
        });

    builder.Services.AddIldAuthentication();
    builder.Services.AddExternalAgentRateLimit();
    builder.Services.AddIldMcpEndpoint();

    builder.Services.AddSignalR();

    // Direct forwarder only — a preview's destination is runtime state (a port
    // allocated when someone pressed Start), so there is no route/cluster config
    // for YARP's routing layer to hold.
    builder.Services.AddHttpForwarder();

    builder.Services.AddCors(options =>
    {
        var allowedOrigins = ILD.Api.Configuration.CorsConfiguration.ParseAllowedOrigins(
            Environment.GetEnvironmentVariable("ILD_ALLOWED_ORIGINS"));
        options.AddPolicy("AllowFrontend", policy =>
            policy.WithOrigins(allowedOrigins)
                .AllowAnyHeader()
                .AllowAnyMethod()
                .AllowCredentials());
    });

    builder.Services.Configure<Microsoft.AspNetCore.Http.Json.JsonOptions>(options =>
    {
        options.SerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
        options.SerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
        options.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.CamelCase));
    });

    var app = builder.Build();

    // Resolving the logger factory is what installs this host's logger as the static Log.Logger, which
    // is kept to close only that one on the way out (see the finally below).
    _ = app.Services.GetRequiredService<ILoggerFactory>();
    hostLogger = Log.Logger;


    var identity = app.Services.GetRequiredService<ILD.Core.Services.Interfaces.IInstanceIdentity>();

    // Attached here rather than injected: the buffer is a sink, so it is built
    // before the container holding the hub is.
    var logNotifier = app.Services.GetRequiredService<ILD.Api.Configuration.SignalRLogNotifier>();
    logBuffer.Appended = entry => _ = logNotifier.LogEntryAppendedAsync(entry);

    // What a restore that died with the previous process left behind: an upload, or a backup half written.
    try
    {
        app.Services.GetRequiredService<ILD.Core.Services.Backup.BackupDirectory>().RemoveStalePartials();
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        Log.Warning(ex, "Could not remove the partial backup files the previous process left behind");
    }

    using (var scope = app.Services.CreateScope())
    {
        var dbContext = scope.ServiceProvider.GetService<AppDbContext>();
        if (dbContext != null)
        {
            // Read the retired Users.SessionToken column before the schema
            // migration drops it — the sign-ins it holds are carried into
            // UserSession rows below so this deploy logs nobody out. Empty on
            // any database that never had the column.
            var carriedSessions = await ILD.Data.Migrations.UserSessionCarryOverMigrator.CaptureAsync(dbContext);

            if (connectionString != null && connectionString.Length > 0)
            {
                dbContext.Database.Migrate();
            }
            else
            {
                dbContext.Database.EnsureCreated();
            }
            Log.Information("Database ready");

            // The absolute-expiry setting ships with this change, so on the one
            // boot that carries sessions across it cannot yet have been edited:
            // the default is the only value it can have.
            var sessionsCarried = await ILD.Data.Migrations.UserSessionCarryOverMigrator.ApplyAsync(
                dbContext,
                carriedSessions,
                DateTime.UtcNow.AddDays(ILD.Core.Services.Interfaces.AppSettingKeys.DefaultSessionMaxDays));
            if (sessionsCarried > 0)
                Log.Information("Carried {Count} existing sign-in(s) into the sessions table", sessionsCarried);

            // Retire the obsolete AI rejectPattern config on already-seeded
            // databases (the seeder is insert-only, so existing rows are never
            // rewritten). Idempotent: a no-op once every node is migrated.
            var rejectMigrated = await ILD.Data.Migrations.AiRejectPatternMigrator.MigrateAsync(dbContext);
            if (rejectMigrated > 0)
                Log.Information("Migrated {Count} AI node(s) from rejectPattern to named custom edges", rejectMigrated);

            // Convert legacy true/false Condition nodes to the switch model
            // (cases + default edge). The executor only reads the switch shape,
            // so this rewrites persisted legacy rows to keep old loops working;
            // it is the sole bridge. Idempotent once migrated.
            var conditionsMigrated = await ILD.Data.Migrations.ConditionSwitchMigrator.MigrateAsync(dbContext);
            if (conditionsMigrated > 0)
                Log.Information("Migrated {Count} Condition node(s) from true/false to the switch model", conditionsMigrated);

            // Declare every node's outputs in config.outputs, across every stored
            // template version. Runs after the Condition migration, which may still
            // be writing the case names it declares. Idempotent once migrated.
            var outputsMigrated = await ILD.Data.Migrations.NodeOutputsMigrator.MigrateAsync(dbContext);
            if (outputsMigrated > 0)
                Log.Information("Migrated {Count} loop node(s) to declared outputs", outputsMigrated);

            var prCommentTemplatesDropped = await ILD.Data.Migrations.PrCommentTemplateMigrator.MigrateAsync(dbContext);
            if (prCommentTemplatesDropped > 0)
                Log.Information("Dropped the unused PR comment template from {Count} loop node(s)", prCommentTemplatesDropped);

            var settingsConverted = await ILD.Core.Services.Implementations.LegacySettingsConversion.ConvertAsync(
                dbContext, scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ILD.Core.Services.Implementations.LegacySettingsConversion)));
            if (settingsConverted > 0)
                Log.Information("Converted the settings of {Count} AI provider(s) and agent(s) into the CLI's own JSON", settingsConverted);

            var networkModesRenamed = await ILD.Data.Migrations.NetworkModeMonitorMigrator.MigrateAsync(dbContext);
            if (networkModesRenamed > 0)
                Log.Information("Renamed the stored network mode off to monitor: it logged every connection, and off now means no proxy");

            // Pull any historically offloaded event payloads back inline into the
            // DB. The payload files lived on the ephemeral /app layer, so this also
            // clears dangling paths whose files a redeploy already wiped.
            var payloadsInlined = await ILD.Data.Migrations.EventLogPayloadInliningMigrator.MigrateAsync(dbContext);
            if (payloadsInlined > 0)
                Log.Information("Inlined {Count} offloaded event-log payload(s) into the database", payloadsInlined);

            if (ILD.Data.Security.SecretProtector.IsEnabled)
                Log.Information("Secret encryption-at-rest is enabled (ILD_SECRET_KEY set)");
            else
                Log.Warning("ILD_SECRET_KEY is not set — API keys and CLI settings are stored in plaintext. Set it to enable encryption-at-rest.");

            if (ILD.Data.Security.SessionTokenHasher.IsPeppered)
                Log.Information("Session tokens are hashed with a keyed pepper (ILD_SESSION_TOKEN_PEPPER set)");
            else
                Log.Warning("ILD_SESSION_TOKEN_PEPPER is not set — session tokens are hashed unkeyed, so anyone who can write the UserSessions table can mint a sign-in. Set it (setting it signs every device out once).");

            // No agent launch survives the process that started it, so no token issued before this start is live.
            await scope.ServiceProvider.GetRequiredService<ILD.Core.Services.Interfaces.IAgentTokenService>().RevokeAllLiveAsync();
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ILD_AGENT_TOKEN")))
                Log.Warning("ILD_AGENT_TOKEN is ignored: ILD issues each run and chat its own agent token.");

            // Before any run can start again: the token-bearing files of runs killed
            // with the previous process (see AgentRunFiles). Open runs and existing
            // chats keep their pi extension.
            try
            {
                var active = await ILD.Api.Services.LiveRunIds.GetAsync(dbContext, CancellationToken.None);
                var sweepLogger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>()
                    .CreateLogger(typeof(ILD.Core.Services.Implementations.AgentRunFiles));
                if (!await ILD.Core.Services.Implementations.AgentRunFiles.SweepAtStartupAsync(scope.ServiceProvider.GetRequiredService<ILD.Core.Services.RunHosts.IRunHost>(), active, sweepLogger))
                    Log.Warning("Could not remove every token-bearing agent file the previous process left behind; see the warnings above");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warning(ex, "Could not sweep the token-bearing agent files the previous process left behind");
            }

            var templateStore = scope.ServiceProvider.GetRequiredService<ILD.Data.Stores.Interfaces.ILoopTemplateStore>();
            var mgr = scope.ServiceProvider.GetRequiredService<ILD.Core.Services.Interfaces.ILoopTemplateManager>();
            await ILD.Api.Configuration.TemplateSeeder.SeedAsync(templateStore, mgr);

            var settingStore = scope.ServiceProvider.GetRequiredService<ILD.Data.Stores.Interfaces.IAppSettingStore>();
            await ILD.Api.Configuration.TemplateSeeder.SeedWorkItemServerAsync(settingStore);
            await identity.RefreshNameAsync();

            // Recorded once, here, before any work item is read: an item created after it gets no permissions from its old tags (ADR-0047).
            await scope.ServiceProvider.GetRequiredService<ILD.Core.Services.Implementations.WorkItemPermissionCutoff>().GetAsync();

            // When the remote work-item scheduler is enabled, startup recovery
            // belongs to RemoteWorkItemStartupReconciler: it consults the
            // server before resuming, takes back a work item whose claim timed
            // out, and cancels the run only if that is refused or the item is
            // finished, gone or moved away.
            var schedulerOpts = scope.ServiceProvider
                .GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<ILD.Core.Services.Remote.WorkItemSchedulerOptions>>()
                .CurrentValue;
            // Subscribe the chat-follow recorder before any run is resumed, so a recovered run that parks or ends wakes its followers.
            foreach (var recorder in scope.ServiceProvider.GetServices<Microsoft.Extensions.Hosting.IHostedService>()
                         .OfType<ILD.Core.Services.Implementations.ChatFollowRecorder>())
                recorder.Attach();

            // Before any run is resumed, here or by the scheduler's reconciler, so no check of this process is taken for a left one.
            await ActivatorUtilities.CreateInstance<ILD.Core.Services.Implementations.Checks.CheckExecutionRecovery>(scope.ServiceProvider).RunAsync();

            if (!schedulerOpts.Enabled || string.IsNullOrWhiteSpace(schedulerOpts.BaseUrl))
            {
                var recovery = scope.ServiceProvider.GetRequiredService<ILD.Core.Services.Interfaces.IRecoveryManager>();
                foreach (var runId in await recovery.GetRecoverableRunIdsAsync())
                {
                    try { await recovery.RecoverRunAsync(runId); }
                    catch (Exception ex) { Log.Warning(ex, "Recovery failed for run {RunId}", runId); }
                }
            }
        }
    }

    app.UseMiddleware<ModelGatewayMiddleware>();

    app.UseSerilogRequestLogging(options => options.GetLevel = (context, _, exception) =>
        ClientGoneMiddleware.Ended(context) ? LogEventLevel.Debug
        : exception != null || context.Response.StatusCode > 499 ? LogEventLevel.Error
        : LogEventLevel.Information);
    app.UseMiddleware<ClientGoneMiddleware>();

    // Send WebSocket keepalive (Ping) frames well inside the idle timeout of
    // typical reverse proxies, so long-lived interactive terminals don't get
    // torn down as idle and surface to the browser as an abnormal 1006 close.
    // Registered here so the preview proxy below can pass upgrades through.
    app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });

    // Worktree previews are served on wildcard subdomains of
    // ILD_PREVIEW_PROXY_BASE, and this sits ahead of everything that would claim
    // or rewrite their responses: the SPA's static files and fallback (which in a
    // built image would answer a preview request with ILD's own index.html),
    // authentication (a preview is a foreign app and cannot carry an ILD session
    // token), CORS (which terminates preflights and would answer on the preview's
    // behalf), and the security headers, whose deliberately strict
    // `default-src 'self'` CSP is right for the ILD UI and wrong for somebody
    // else's application. It matches only hostnames under the configured base —
    // every other request, the whole UI and API included, passes through
    // untouched. Unset the variable to switch it off.
    app.UseMiddleware<PreviewProxyMiddleware>();

    if (!app.Environment.IsDevelopment())
    {
        app.UseHsts();
    }
    app.UseSecurityHeaders();
    app.UseCors("AllowFrontend");
    app.UseMiddleware<RequestTooLargeMiddleware>();
    app.UseMiddleware<MaintenanceMiddleware>();
    app.UseMiddleware<RunPodLostMiddleware>();
    app.UseMiddleware<WorkItemClaimedMiddleware>();

    var wwwroot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
    // Vite names every file under assets/ by its content hash, so a new build
    // names new files and those can be cached for good. Everything else, the
    // shell above all, is revalidated on each use, or a browser keeps loading
    // the previous release until a hard refresh. By the time a response is
    // prepared, the request path is the served file's: UseDefaultFiles and
    // MapFallbackToFile both rewrite it, so the shell answering an unknown
    // /assets/ URL is never long-cached.
    var spaFiles = new StaticFileOptions
    {
        OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl =
            ctx.Context.Request.Path.StartsWithSegments("/assets")
                ? "public, max-age=31536000, immutable"
                : "no-cache",
    };
    if (Directory.Exists(wwwroot))
    {
        app.UseDefaultFiles();
        app.UseStaticFiles(spaFiles);
    }

    // Authorization is per-endpoint from here on, under a user-only fallback
    // policy (see ILD.Api/Authentication/IldAuthentication.cs): every endpoint
    // below is user-only unless it says otherwise. Static files are served above
    // this point and so stay anonymous, as they must for the SPA shell to load.
    app.UseRouting();
    app.UseAuthentication();
    app.UseMiddleware<ExternalAgentAuditMiddleware>();
    app.UseRateLimiter();
    app.UseAuthorization();
    app.UseMiddleware<SessionConnectionMiddleware>();

    app.MapControllers();
    app.MapIldMcpEndpoint();
    app.MapHub<LoopRunHub>("/hubs/loop-run");
    app.MapHub<WorkItemHub>("/hubs/work-item");
    app.MapHub<ChatHub>("/hubs/chat");

    if (Directory.Exists(wwwroot))
    {
        // An unknown path under a non-SPA prefix is a 404 for a client that
        // expects JSON, not ILD's index.html: the SPA fallback below is a
        // catch-all and would otherwise answer them with a 200 and a page. Left
        // under the fallback policy, so an unknown path still tells an anonymous
        // caller nothing.
        foreach (var prefix in new[] { "/api", "/hubs", "/metrics", ILD.Api.Mcp.ExternalAgentMcp.Path })
        {
            app.MapFallback($"{prefix}/{{**rest}}", () => Results.NotFound());
        }

        // The SPA shell itself is anonymous — it is what renders the login screen.
        app.MapFallbackToFile("index.html", spaFiles).AllowAnonymous();
    }

    await app.RunAsync();
}
finally
{
    // Only this host's own logger. A test host that stops lets this run after the next host has
    // installed its logger, and closing the static one then silences that host.
    if (hostLogger is null || ReferenceEquals(Log.Logger, hostLogger))
        Log.CloseAndFlush();
}

// Required for WebApplicationFactory<Program> in integration tests.
public partial class Program;
