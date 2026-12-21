using ILD.Api.Configuration;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ILD.Api.Controllers;

/// <summary>
/// State of the first-run "Set up ILD" checklist. The checklist is shown only while the instance lacks a repository, an AI
/// provider or a live loop template, and never after <see cref="AppSettingKeys.SetupState"/> is set.
/// </summary>
[ApiController]
[Route("api/v1/setup")]
public class SetupController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly IAppSettingStore _settings;
    private readonly ILoopTemplateStore _templateStore;
    private readonly ILoopTemplateManager _templateManager;

    public SetupController(AppDbContext db, IAppSettingStore settings, ILoopTemplateStore templateStore, ILoopTemplateManager templateManager)
    {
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

        var state = (await _settings.GetByKeyAsync(AppSettingKeys.SetupState, ct))?.Value;
        if (string.IsNullOrEmpty(state) && canRun)
        {
            // Written the first time everything exists, so the checklist stays gone whatever is deleted later and
            // an install that upgrades with everything in place never sees it.
            state = AppSettingKeys.SetupCompleted;
            await _settings.UpsertAsync(AppSettingKeys.SetupState, state, ct);
        }

        return Ok(new
        {
            hasRepository,
            hasAiProvider,
            hasLoopTemplate,
            canRun,
            showChecklist = string.IsNullOrEmpty(state) && !canRun,
        });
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
