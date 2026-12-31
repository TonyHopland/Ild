using System.Text.RegularExpressions;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Tools;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ILD.Api.Controllers;

/// <summary>
/// The tools every run and chat gets from the toolchain store, and what else the store holds. User-only, like everything
/// outside the agent API: no agent, run or repository changes the list.
/// </summary>
[ApiController]
[Route("api/v1/store-tools")]
public sealed partial class StoreToolsController(
    IUserToolStore tools, UserToolSignal signal, RunHostSelection runHost, IStoreHoldingStore holdings, IProviderStore providers, TimeProvider time,
    StoreCleanUp storeCleanUp, ToolSettings toolSettings, IAppSettingStore appSettings) : ControllerBase
{
    public sealed class ToolRequest
    {
        public UserToolKind Kind { get; set; }

        /// <summary>Of a script entry; a by-name entry is named by its spec.</summary>
        public string? Name { get; set; }

        public string? Spec { get; set; }
        public string? Script { get; set; }
        public string? BinFolder { get; set; }
    }

    // Answered from what was saved, so it neither starts a container nor waits for one.
    [HttpGet]
    public async Task<IActionResult> GetAll(CancellationToken ct)
    {
        // Before what the store holds is read, so that a clean-up told as done never comes with the list from before it ended.
        var cleanUp = storeCleanUp.Last;
        var listed = await tools.GetAllAsync(ct);
        var held = SavedStoreHoldings.Read(await holdings.GetAllAsync(ct));
        var retired = await tools.GetRetiredAsync(ct);
        long? BytesOf(Guid? install) => held.FirstOrDefault(h => h.Key == $"user/{install:N}")?.Items.FirstOrDefault()?.Bytes;
        object? Older(string name)
        {
            var sizes = retired.Where(r => r.Name == name).Select(r => BytesOf(r.InstallId)).ToList();
            return sizes.Count == 0 ? null : new { count = sizes.Count, bytes = sizes.Contains(null) ? null : sizes.Sum() };
        }
        var saved = await SavedToolSettings.ReadAsync(appSettings, ct);
        var unusedDays = toolSettings.UnusedDays(saved);
        var inventory = StoreInventory.From(
            held,
            (await providers.GetAllRepositoriesAsync()).ToDictionary(r => r.Id, r => r.Name),
            [.. listed.Select(t => t.InstallId).OfType<Guid>(), .. retired.Select(r => r.InstallId)],
            time.GetUtcNow(),
            unusedDays > 0 ? TimeSpan.FromDays(unusedDays) : null);
        return Ok(new
        {
            enabled = runHost.UserTools?.Enabled == true,
            tools = listed.Select(t => View(t, BytesOf(t.InstallId), Older(t.Name))),
            inventory.Languages,
            inventory.RepositoryTools,
            inventory.Agents,
            inventory.ReadAt,
            inventory.TotalBytes,
            inventory.TotalIncomplete,
            cleanUp,
            settings = new
            {
                toolsAutoUpdate = toolSettings.ToolsAutoUpdate(saved),
                agentsAutoUpdate = toolSettings.AgentsAutoUpdate(saved),
                toolSettings.FollowsNewVersions,
                unusedDays,
                overridden = toolSettings.Overridden(saved),
            },
        });
    }

    /// <summary>Removes what the store has not been asked for in two days; how it goes is in <see cref="GetAll"/>.</summary>
    [HttpPost("clean-up")]
    public IActionResult CleanUp()
    {
        if (runHost.UserTools?.Enabled != true) return Conflict(new { error = "The toolchain store is off" });
        storeCleanUp.Start();
        return Accepted();
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] ToolRequest request, CancellationToken ct)
    {
        var (definition, problem) = Read(request);
        if (definition is null) return BadRequest(new { error = problem });
        definition.Id = Guid.NewGuid();
        definition.CreatedAt = DateTime.UtcNow;
        if ((await tools.GetAllAsync(ct)).Any(t => t.Name == definition.Name))
            return BadRequest(new { error = NameTaken(definition.Name) });
        try
        {
            await tools.AddAsync(definition, ct);
        }
        catch (DbUpdateException)
        {
            // The unique index caught what the read above could not: two saves racing.
            return BadRequest(new { error = NameTaken(definition.Name) });
        }
        signal.Raise();
        return CreatedAtAction(nameof(GetAll), View(definition));
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] ToolRequest request, CancellationToken ct)
    {
        if ((await tools.GetAllAsync(ct)).FirstOrDefault(t => t.Id == id) is not { } existing) return NotFound();
        request.Kind = existing.Kind;
        if (existing.Kind == UserToolKind.ByScript) request.Name = existing.Name;
        var (definition, problem) = Read(request);
        if (definition is null) return BadRequest(new { error = problem });
        if (definition.Name != existing.Name)
            return BadRequest(new { error = $"This entry is {existing.Name}; add another entry for {definition.Name}" });

        var saved = await tools.ChangeAsync(id, t =>
        {
            (t.Spec, t.Script, t.BinFolder) = (definition.Spec, definition.Script, definition.BinFolder);
            (t.State, t.Reinstall) = (UserToolState.Queued, true);
            t.Revision++;
            return true;
        }, ct);
        if (saved is null) return NotFound();
        signal.Raise();
        return Ok(View(saved));
    }

    /// <summary>Retries a failed install, or looks for a newer version now.</summary>
    [HttpPost("{id:guid}/install")]
    public async Task<IActionResult> Install(Guid id, CancellationToken ct)
    {
        var saved = await tools.ChangeAsync(id, t =>
        {
            if (t.State is UserToolState.Queued or UserToolState.Installing) return false;
            t.State = UserToolState.Queued;
            t.Revision++;
            return true;
        }, ct);
        if (saved is not null) signal.Raise();
        else if ((await tools.GetAllAsync(ct)).All(t => t.Id != id)) return NotFound();
        return NoContent();
    }

    // What it installed is removed within hours, once nothing mounts it (ToolchainStore.RemoveRetiredInstallsAsync).
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
        => await tools.DeleteAsync(id, ct) ? NoContent() : NotFound();

    private static (UserTool? Tool, string? Problem) Read(ToolRequest request)
    {
        if (request.Kind == UserToolKind.ByName)
        {
            var spec = request.Spec?.Trim() ?? "";
            if (spec.Length > UserTool.MaxSpecLength || RunTool.Parse(spec) is not { } parsed)
                return (null, "Give a mise tool spec, e.g. terraform, android-sdk or npm:prettier@3");
            var derived = NotInName().Replace(parsed.Name, "-").Trim('-', '.');
            if (derived.Length > UserTool.MaxNameLength) return (null, $"A tool's name is at most {UserTool.MaxNameLength} characters");
            return (new UserTool { Kind = UserToolKind.ByName, Name = derived, Spec = spec }, null);
        }

        var name = request.Name?.Trim() ?? "";
        if (name.Length > UserTool.MaxNameLength || !NamePattern().IsMatch(name))
            return (null, "Give the tool a name of lower-case letters, digits, dots, dashes and underscores, e.g. chrome");
        var script = request.Script ?? "";
        if (string.IsNullOrWhiteSpace(script)) return (null, "Give the script that installs the tool");
        if (script.Length > UserTool.MaxScriptLength) return (null, $"A script is at most {UserTool.MaxScriptLength / 1024} KiB");
        var bin = (request.BinFolder?.Trim() ?? "").Trim('/');
        if (bin == ".") bin = "";
        if (bin.Length > UserTool.MaxBinFolderLength || !BinPattern().IsMatch(bin) || bin.Split('/').Contains(".."))
            return (null, "Name the folder of the programs relative to the tool's folder, e.g. bin");
        return (new UserTool { Kind = UserToolKind.ByScript, Name = name, Script = script, BinFolder = bin }, null);
    }

    private static string NameTaken(string name) => $"A tool named {name} is already listed";

    private static object View(UserTool t, long? bytes = null, object? older = null) => new
    {
        bytes,
        older,
        id = t.Id,
        name = t.Name,
        kind = t.Kind,
        spec = t.Spec,
        script = t.Script,
        binFolder = t.BinFolder,
        state = t.State,
        installed = t.InstallId is not null,
        version = t.Version,
        error = t.Error,
        log = t.Log,
        path = $"{RunToolStore.UserToolsRoot}/{t.Name}/current",
    };

    [GeneratedRegex("[^a-z0-9._-]+")]
    private static partial Regex NotInName();

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]*$")]
    private static partial Regex NamePattern();

    [GeneratedRegex("^[A-Za-z0-9._+/-]*$")]
    private static partial Regex BinPattern();
}
