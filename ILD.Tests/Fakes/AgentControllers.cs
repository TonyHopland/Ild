using ILD.Api.Controllers;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace ILD.Tests.Fakes;

/// <summary>The agent surface's controllers over one set of services, each sharing <see cref="ControllerContext"/>.</summary>
internal sealed class AgentControllers(
    IWorkItemManager workItems,
    ILoopTemplateManager templates,
    ILoopRunStore runs,
    AppDbContext db,
    IWorkItemPreview preview,
    IAgentSessionResolver sessions,
    IActorPolicy actors)
{
    public ControllerContext ControllerContext { get; set; } = new();

    public AgentAttachmentsController Attachments => With(new AgentAttachmentsController(workItems, runs, sessions, actors));
    public AgentChecksController Checks => With(new AgentChecksController(workItems, runs, sessions, actors));
    public AgentIssuesController Issues => With(new AgentIssuesController(workItems, runs, sessions, actors));
    public AgentLoopRunsController LoopRuns => With(new AgentLoopRunsController(workItems, runs, db, sessions, actors));
    public AgentLoopTemplatesController LoopTemplates => With(new AgentLoopTemplatesController(workItems, templates, runs, db, sessions, actors));
    public AgentPrReviewController PrReview => With(new AgentPrReviewController(workItems, runs, sessions, actors));
    public AgentPreviewController Preview => With(new AgentPreviewController(workItems, runs, preview, sessions, actors));
    public AgentRepositoriesController Repositories => With(new AgentRepositoriesController(workItems, runs, db, sessions, actors));
    public AgentRequestsController Requests => With(new AgentRequestsController(workItems, runs, sessions, actors));
    public AgentRunControlController RunControl => With(new AgentRunControlController(workItems, runs, sessions, actors));
    public AgentVariablesController Variables => With(new AgentVariablesController(workItems, runs, sessions, actors));
    public AgentWorkItemsController WorkItems => With(new AgentWorkItemsController(workItems, runs, db, sessions, actors));
    public AgentWorktreeController Worktree => With(new AgentWorktreeController(workItems, runs, sessions, actors));

    private T With<T>(T controller) where T : AgentControllerBase
    {
        controller.ControllerContext = ControllerContext;
        return controller;
    }
}
