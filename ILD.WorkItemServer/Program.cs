using System.Reflection;
using ILD.WorkItemServer.Attachments;
using ILD.WorkItemServer.Auth;
using ILD.WorkItemServer.Backup;
using ILD.WorkItemServer.Hosting;
using ILD.WorkItemServer.Services;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Serilog;
using Serilog.Events;
using Serilog.Formatting.Json;

namespace ILD.WorkItemServer;

public sealed class WorkItemServerProgram
{
    public static void Main(string[] args) => CreateApp(args).Run();

    /// <summary>
    /// Build the configured <see cref="WebApplication"/> without running it.
    /// Exposed so integration tests can stand the server up against an
    /// in-memory database via <c>WebApplicationFactory</c>.
    /// </summary>
    public static WebApplication CreateApp(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        var logLevel = Enum.TryParse<LogEventLevel>(
            Environment.GetEnvironmentVariable("WORKITEM_LOG_LEVEL"), ignoreCase: true, out var parsedLevel)
                ? parsedLevel
                : LogEventLevel.Information;

        builder.Host.UseSerilog((context, _, loggerConfiguration) =>
        {
            loggerConfiguration
                .Enrich.FromLogContext()
                .MinimumLevel.Is(logLevel);

            if (context.Configuration.GetValue("Serilog:WriteToConsole", true))
            {
                loggerConfiguration.WriteTo.Console(new JsonFormatter());
            }
        });

        var dataPath = Environment.GetEnvironmentVariable("WORKITEM_DATA_PATH")
            ?? builder.Configuration["WorkItemServer:DataPath"]
            ?? "data";
        if (!Directory.Exists(dataPath))
            Directory.CreateDirectory(dataPath);

        var connectionString = Environment.GetEnvironmentVariable("WORKITEM_DB_CONNECTION_STRING")
            ?? builder.Configuration["WORKITEM_DB_CONNECTION_STRING"];
        var hasDatabase = !string.IsNullOrEmpty(connectionString);

        if (connectionString is { Length: > 0 })
        {
            var pooledConnectionString = NpgsqlPoolDefaults.Apply(connectionString, "ILD.WorkItemServer", maxPoolSize: 8);
            builder.Services.AddDbContext<WorkItemServerDbContext>(opt =>
                opt.UseNpgsql(pooledConnectionString, npg => npg.MigrationsHistoryTable("__EFMigrationsHistory", "public")));
            // The backup endpoints are served whenever an archive is registered.
            builder.Services.AddScoped<IDatabaseArchive>(sp =>
                new PostgresDatabaseArchive<WorkItemServerDbContext>(sp.GetRequiredService<WorkItemServerDbContext>(), ArchiveDatabase.WorkItems));
        }
        // When no connection string is set (e.g. integration tests), skip registration
        // so no Npgsql internal services are registered. The test factory substitutes
        // its own DbContext in ConfigureServices.

        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<ImportGate>();
        builder.Services.AddSingleton(ClaimTimeout.From(builder.Configuration));
        builder.Services.AddScoped<IWorkItemService, WorkItemService>();
        builder.Services.AddScoped<IWorkItemAttachmentService, WorkItemAttachmentService>();

        // Attachment sizes are read once, here: the same variables are set on the
        // ILD container, and both processes enforce them independently.
        builder.Services.AddSingleton(AttachmentLimits.FromEnvironment());
        builder.Services.AddOptions<FormOptions>()
            .Configure<AttachmentLimits>((form, attachmentLimits) =>
            {
                form.MultipartBodyLengthLimit = attachmentLimits.MaxRequestBytes;
                // A file within the limit is buffered in memory, so an accepted
                // upload never reaches a temp file.
                form.MemoryBufferThreshold = (int)Math.Min(attachmentLimits.MaxBytesPerFile, int.MaxValue);
            });

        builder.Services.Configure<ApiKeyOptions>(opts =>
        {
            opts.Keys = Environment.GetEnvironmentVariable("WORKITEM_API_KEYS")
                ?? builder.Configuration["WorkItemServer:ApiKeys"]
                ?? string.Empty;
        });

        builder.Services.AddControllers();
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddOpenApi();

        // The stale-reclaim and work-queue reconcile backstops open a scoped
        // WorkItemService — and therefore a WorkItemServerDbContext — on every
        // pass. Register them only when a database is configured: without a
        // connection string no DbContext is registered (see above), so resolving
        // WorkItemService threw "Unable to resolve WorkItemServerDbContext" on
        // every pass (every 30s). A DB-less process has nothing for them to act
        // on; integration tests substitute their own DbContext and exercise the
        // reconcile/reclaim logic directly rather than through the hosted loop.
        if (hasDatabase)
        {
            builder.Services.AddHostedService<StaleWorkItemReclaimer>();
            builder.Services.AddHostedService<WorkQueueReconciler>();
        }

        var app = builder.Build();

        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetService<WorkItemServerDbContext>();
            if (db != null)
            {
                if (connectionString != null && connectionString.Length > 0)
                {
                    db.Database.Migrate();
                }
                else
                {
                    db.Database.EnsureCreated();
                }
            }
        }

        // Surface the build-time informational version (CI stamps it to the
        // release tag via -p:Version; see docs/adr/0012) so the published
        // image's in-image version matches its tag.
        var version = typeof(WorkItemServerProgram).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
        app.MapGet("/health", () => Results.Ok(new { status = "ok", version }));
        // Short-circuited: a browser asks for this by itself and has no key to send.
        app.MapGet("/favicon.ico", (HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "public, max-age=86400";
            return Results.Stream(typeof(WorkItemServerProgram).Assembly.GetManifestResourceStream("ild.svg")!, "image/svg+xml");
        }).ShortCircuit();
        // A proxy answers 404 too while this server is down: ILD takes one for "no such item" only with this on it.
        app.Use((ctx, next) =>
        {
            ctx.Response.Headers["X-WorkItem-Server"] = "1";
            return next(ctx);
        });
        app.UseMiddleware<ApiKeyMiddleware>();
        app.UseMiddleware<InstanceMiddleware>();
        app.UseMiddleware<ActorMiddleware>();
        app.MapControllers();

        return app;
    }
}
