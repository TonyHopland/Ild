using System.Text.Json;
using ILD.Core.Services.Implementations.PackageFeeds;
using ILD.Core.Services.RunHosts.Tools;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

/// <summary>Wakes <see cref="UserToolWorker"/> when the list in Settings changed.</summary>
public sealed class UserToolSignal
{
    private readonly SemaphoreSlim _changed = new(0, 1);

    public void Raise()
    {
        try { _changed.Release(); }
        catch (SemaphoreFullException) { }
    }

    public Task WaitAsync(TimeSpan atMost, CancellationToken ct) => _changed.WaitAsync(atMost, ct);
}

/// <summary>The retired installs in ILD's database.</summary>
public sealed class RetiredToolInstalls(IServiceScopeFactory scopes) : IRetiredInstalls
{
    public async Task<IReadOnlyList<Guid>> RetiredBeforeAsync(DateTimeOffset before, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IUserToolStore>().RetiredBeforeAsync(before.UtcDateTime, ct);
    }

    public async Task ForgetAsync(IReadOnlyCollection<Guid> installs, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IUserToolStore>().ForgetRetiredAsync(installs, ct);
    }
}

/// <summary>
/// Keeps the tools listed in Settings in the toolchain store: installs what is new or was asked for, looks for newer
/// versions, and tells pruning what is installed. One install at a time.
/// </summary>
public sealed class UserToolWorker(
    IUserToolHost? host, IServiceScopeFactory scopes, UserToolSignal signal, TimeProvider time, ILogger<UserToolWorker> logger)
    : BackgroundService
{
    /// <summary>The installed versions, as runs and chats mount them.</summary>
    public static async Task<IReadOnlyList<RunUserTool>> InstalledAsync(IServiceScopeFactory scopes, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var tools = await scope.ServiceProvider.GetRequiredService<IUserToolStore>().GetAllAsync(ct);
        return tools.Select(Installed).OfType<RunUserTool>().ToList();
    }

    private static RunUserTool? Installed(UserTool tool)
        => tool.InstallId is { } install
            ? new RunUserTool(
                tool.Name, install, tool.Version ?? "",
                JsonSerializer.Deserialize<string[]>(tool.PathJson ?? "[]") ?? [],
                JsonSerializer.Deserialize<Dictionary<string, string>>(tool.VariablesJson ?? "{}") ?? [])
            : null;

    // The store puts the provider on the PATH of every listed .NET SDK that can use it, unless it could not be had.
    private static bool LacksCredentialProvider(UserTool tool)
        => tool.Kind == UserToolKind.ByName && RunTool.Parse(tool.Spec)?.Name == "dotnet"
            && Installed(tool) is { } installed && NuGetCredentialProvider.FoundOnPathBy(installed.Version)
            && !installed.Path.Any(p => p.Contains("/nuget-credprovider/", StringComparison.Ordinal));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (host is not { Enabled: true }) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PassAsync(stoppingToken);
                await signal.WaitAsync(TimeSpan.FromMinutes(1), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                logger.LogWarning(ex, "Could not keep the tools listed in Settings up to date; trying again");
                await Task.Delay(TimeSpan.FromMinutes(1), time, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    internal async Task PassAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IUserToolStore>();

        // First, so that a long install does not keep the others from being told to pruning.
        foreach (var tool in await store.GetAllAsync(ct))
        {
            if (Installed(tool) is not { } installed) continue;
            try
            {
                if (await host!.CheckAsync(installed, ct)) continue;
                logger.LogWarning("The toolchain store no longer holds the tool {Tool}; installing it again", tool.Name);
                await store.ChangeAsync(tool.Id, t =>
                {
                    if (t.InstallId != installed.Install) return false;
                    (t.InstallId, t.Version, t.PathJson, t.VariablesJson, t.State) = (null, null, null, null, UserToolState.Queued);
                    return true;
                }, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
            {
                logger.LogWarning(ex, "Could not check the tool {Tool} in the toolchain store", tool.Name);
            }
        }

        var refresh = await host!.RefreshAsync(ct);
        foreach (var tool in (await store.GetAllAsync(ct)).Where(t => Due(t, refresh)))
            await InstallAsync(store, tool.Id, ct);
    }

    // One worker installs, so an entry still installing when a pass starts was left so: by a stopped ILD, or an install that threw.
    private bool Due(UserTool tool, TimeSpan? refresh)
        => tool.State is UserToolState.Queued or UserToolState.Installing
            || refresh is { } interval && (tool.CheckedAt is not { } at || time.GetUtcNow().UtcDateTime - at >= interval);

    private async Task InstallAsync(IUserToolStore store, Guid id, CancellationToken ct)
    {
        // Only a person queues an entry that has a version installed; an automatic check finds it installed or failed.
        var queued = false;
        if (await store.ChangeAsync(id, t =>
        {
            queued = t.State == UserToolState.Queued;
            t.State = UserToolState.Installing;
            return true;
        }, ct) is not { } tool) return;
        var revision = tool.Revision;
        var result = await host!.InstallAsync(new UserToolRequest(
            tool.Id, tool.Name, tool.Kind, tool.Spec, tool.Script, tool.BinFolder, tool.InstallId is not null && !tool.Reinstall, tool.Version,
            LacksCredentialProvider(tool), ByHand: queued), ct);

        var recorded = await store.ChangeAsync(id, t =>
        {
            // Edited or asked for again meanwhile: it is queued, and this result is of what it was.
            if (t.Revision != revision) return false;
            t.CheckedAt = time.GetUtcNow().UtcDateTime;
            t.Error = result.Error;
            t.State = result.Outcome == UserToolOutcome.Failed ? UserToolState.Failed : UserToolState.Installed;
            if (result.Outcome != UserToolOutcome.NothingNewer) t.Log = result.Log;
            if (result.Tool is { } made)
            {
                t.InstallId = made.Install;
                t.Version = made.Version.Length == 0 ? null : made.Version;
                t.PathJson = JsonSerializer.Serialize(made.Path);
                t.VariablesJson = JsonSerializer.Serialize(made.Variables);
                t.Reinstall = false;
            }
            return true;
        }, ct);
        if (recorded is null && result.Tool is { } unwanted) await store.RetireAsync(unwanted.Install, tool.Name, ct);
        if (result.Outcome == UserToolOutcome.Failed)
            logger.LogWarning("Could not install the tool {Tool}: {Error}", tool.Name, result.Error);
    }
}
