using ILD.Api.Configuration;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ILD.Api.Controllers;

/// <summary>
/// State of the first-run "Set up ILD" checklist. It is shown only on an instance that lacked a repository, an AI provider
/// or a live loop template when first read, and stays until all three and a first work item exist, or a person dismisses it.
/// <see cref="AppSettingKeys.SetupState"/> holds where it is.
/// </summary>
[ApiController]
[Route("api/v1/setup")]
public class SetupController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly IAppSettingStore _settings;
    private readonly ILoopTemplateStore _templateStore;
    private readonly ILoopTemplateManager _templateManager;
    private readonly IWorkItemManager _workItemManager;

    public SetupController(
        AppDbContext db, IAppSettingStore settings, ILoopTemplateStore templateStore,
        ILoopTemplateManager templateManager, IWorkItemManager workItemManager)
    {
        _workItemManager = workItemManager;
        _db = db;
        _settings = settings;
        _templateStore = templateStore;
        _templateManager = templateManager;
    }

    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        var hasRepository = await _db.Repositories.AnyAsync(ct);
        var hasAiProvider = await _db.AiProviders.AnyAsync(ct);
        var hasLoopTemplate = await _db.LoopTemplates.AnyAsync(t => !t.IsArchived, ct);
        var canRun = hasRepository && hasAiProvider && hasLoopTemplate;

        var state = (await _settings.GetByKeyAsync(AppSettingKeys.SetupState, ct))?.Value ?? string.Empty;
        var finished = state is AppSettingKeys.SetupCompleted or AppSettingKeys.SetupDismissed;

        // Only asked while the checklist could still be showing, and only once the first three steps are done.
        var hasWorkItem = !finished && canRun && await AnyWorkItemAsync();

        if (!finished)
        {
            var next = (state, canRun, hasWorkItem) switch
            {
                // Everything existed before the checklist was ever shown: an upgraded install never sees it.
                ("", true, _) => AppSettingKeys.SetupCompleted,
                (_, true, true) => AppSettingKeys.SetupCompleted,
                // Shown once: from here on it stays until the first work item exists, so step 4 can be used.
                ("", false, _) => AppSettingKeys.SetupStarted,
                _ => state,
            };
            if (next != state)
            {
                state = next;
                await _settings.UpsertAsync(AppSettingKeys.SetupState, state, ct);
            }
            finished = state == AppSettingKeys.SetupCompleted;
        }

        return Ok(new
        {
            hasRepository,
            hasAiProvider,
            hasLoopTemplate,
            hasWorkItem,
            canRun,
            showChecklist = !finished,
        });
    }

    /// <summary>
    /// Whether the work item server holds any work item. When it cannot be reached the answer is "no", which only
    /// keeps the checklist up until the next read.
    /// </summary>
    private async Task<bool> AnyWorkItemAsync()
    {
        try
        {
            return (await _workItemManager.CountByStatusAsync(new WorkItemListQuery())).Values.Sum() > 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException)
        {
            return false;
        }
    }

    [HttpPost("dismiss")]
    public async Task<IActionResult> Dismiss(CancellationToken ct)
    {
        await _settings.UpsertAsync(AppSettingKeys.SetupState, AppSettingKeys.SetupDismissed, ct);
        return NoContent();
    }

    [HttpPost("example-loops")]
    public async Task<IActionResult> ImportExampleLoops()
        => Ok(new { imported = await TemplateSeeder.ImportMissingAsync(_templateStore, _templateManager) });
}
