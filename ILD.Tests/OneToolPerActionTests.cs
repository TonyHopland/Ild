using System.Text.Json;
using ILD.Api.Controllers;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Tests.Integration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace ILD.Tests;

/// <summary>
/// One tool, one action (ADR-0050): the tool that changes a global variable or a loop template, or answers a waiting run, acts
/// under Allow, creates a request under Ask and is refused under Off. A run is not an actor and always asks.
/// </summary>
public sealed class OneToolPerActionTests : IDisposable
{
    private const string Item = "WI-1";

    private readonly TestDb _db = new();
    private readonly Mock<IWorkItemManager> _manager = new();
    private readonly Mock<IGlobalVariableRequestService> _variables = new();
    private readonly Mock<ILoopTemplateRequestService> _templates = new();
    private readonly Mock<IHumanInputRequestService> _answers = new();

    public OneToolPerActionTests()
    {
        _manager.Setup(m => m.GetWorkItemAsync(Item)).ReturnsAsync(new WorkItemView { Id = Item });
        _variables.Setup(v => v.AskAsync(It.IsAny<AgentGlobalVariableRequest>(), It.IsAny<AgentRequester>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GlobalVariableRequestResult(GlobalVariableRequestOutcome.Created, Pending(RequestKinds.GlobalVariable)));
        _variables.Setup(v => v.ChangeAsync(It.IsAny<AgentGlobalVariableRequest>(), It.IsAny<AgentRequester?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GlobalVariableRequestResult(GlobalVariableRequestOutcome.Changed, Variable: new GlobalVariable { Name = "tone", Value = "kind", UpdatedAt = DateTime.UtcNow }));
        _templates.Setup(t => t.AskAsync(It.IsAny<AgentLoopTemplateRequest>(), It.IsAny<AgentRequester>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LoopTemplateRequestResult(LoopTemplateRequestOutcome.Created, Pending(RequestKinds.LoopTemplate), Guid.NewGuid()));
        _templates.Setup(t => t.ChangeAsync(It.IsAny<AgentLoopTemplateRequest>(), It.IsAny<AgentRequester?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LoopTemplateRequestResult(LoopTemplateRequestOutcome.Changed, TemplateId: Guid.NewGuid(), Version: 4));
        _answers.Setup(a => a.AskAsync(Item, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<AgentRequester>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HumanInputRequestResult(HumanInputRequestOutcome.Created, Pending(RequestKinds.AnswerRun)));
        _manager.Setup(m => m.SubmitHumanFeedbackInputAsync(Item, It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<WorkItemActor>())).ReturnsAsync(true);
    }

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Request Pending(string kind) => new() { Id = Guid.NewGuid(), Kind = kind, WorkItemId = Item, State = RequestStates.Pending };

    private static ActorPermissions Permissions(ActorPermissionState state) => new()
    {
        ActOnWorkItems = state, CreateWorkItems = state, ControlRuns = state, AnswerRuns = state,
        ChangeGlobalVariables = state, ChangeLoopTemplates = state, Scope = ActorScope.All,
    };

    private async Task<AgentController> AsGrantAsync(ActorPermissionState state)
    {
        var grant = new ExternalAgentGrant
        {
            Id = Guid.NewGuid(), Name = "ext", TokenHash = Guid.NewGuid().ToString(), CreatedBy = "ada", CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(1), Permissions = Permissions(state),
        };
        _db.Context.ExternalAgentGrants.Add(grant);
        await _db.Context.SaveChangesAsync(Ct);
        return AgentAs(AgentTokenSource.Grant, grant.Id);
    }

    private async Task<AgentController> AsRunAsync()
    {
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "t" };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1, CreatedAt = DateTime.UtcNow };
        var run = new LoopRun
        {
            Id = Guid.NewGuid(), WorkItemId = Item, LoopTemplateVersionId = version.Id, Status = LoopRunStatus.WaitingHuman,
            HumanFeedbackReason = HumanFeedbackReasons.HumanInputNeeded, RecoveryPolicy = RecoveryPolicy.AutoResume,
        };
        _db.Context.AddRange(template, version, run);
        await _db.Context.SaveChangesAsync(Ct);
        return AgentAs(AgentTokenSource.Run, run.Id);
    }

    private AgentController AgentAs(AgentTokenSource source, Guid id)
    {
        var services = new ServiceCollection().AddSingleton(_answers.Object).BuildServiceProvider();
        var controller = new AgentController(
            _manager.Object, new Mock<ILoopTemplateManager>().Object, _db.LoopRuns, _db.Context, new Mock<IWorkItemPreview>().Object,
            new Mock<IChatLoopScratchpad>().Object, new Mock<IChatNotifier>().Object, AgentSessions.Resolver(_db, _manager.Object),
            AgentSessions.Actors(_db, _manager.Object));
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = AgentTokenTestExtensions.AgentPrincipal(source, id), RequestServices = services },
        };
        return controller;
    }

    private static int StatusOf(IActionResult result) => result switch
    {
        ObjectResult o => o.StatusCode ?? 200,
        StatusCodeResult s => s.StatusCode,
        _ => throw new InvalidOperationException(result.GetType().Name),
    };

    private static JsonElement Json(IActionResult result) => JsonSerializer.SerializeToElement(((ObjectResult)result).Value);

    private static readonly AgentGlobalVariableRequest NewValue = new() { Value = "kind", Rationale = "tone" };

    // ---- set_global_variable ----

    [Fact]
    public async Task Setting_a_global_variable_is_refused_under_Off_and_nothing_is_stored_or_written()
    {
        var result = await (await AsGrantAsync(ActorPermissionState.Off)).SetGlobalVariable("tone", NewValue, _variables.Object, Ct);

        Assert.Equal(403, StatusOf(result));
        Assert.False(string.IsNullOrWhiteSpace(Json(result).GetProperty("error").GetString()));
        _variables.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Setting_a_global_variable_under_Ask_creates_a_request_and_says_it_is_waiting()
    {
        var result = await (await AsGrantAsync(ActorPermissionState.Ask)).SetGlobalVariable("tone", NewValue, _variables.Object, Ct);

        Assert.Equal(202, StatusOf(result));
        Assert.Equal(RequestKinds.GlobalVariable, Json(result).GetProperty("kind").GetString());
        Assert.Contains("a person approves or rejects", Json(result).GetProperty("note").GetString());
        _variables.Verify(v => v.AskAsync(It.Is<AgentGlobalVariableRequest>(r => r.Name == "tone"), It.IsAny<AgentRequester>(), It.IsAny<CancellationToken>()), Times.Once);
        _variables.Verify(v => v.ChangeAsync(It.IsAny<AgentGlobalVariableRequest>(), It.IsAny<AgentRequester?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Setting_a_global_variable_under_Allow_writes_it_at_once_and_asks_for_nothing()
    {
        var result = await (await AsGrantAsync(ActorPermissionState.Allow)).SetGlobalVariable("tone", NewValue, _variables.Object, Ct);

        Assert.Equal(200, StatusOf(result));
        Assert.True(Json(result).GetProperty("changed").GetBoolean());
        _variables.Verify(v => v.ChangeAsync(It.Is<AgentGlobalVariableRequest>(r => r.Name == "tone"), It.IsAny<AgentRequester?>(), It.IsAny<CancellationToken>()), Times.Once);
        _variables.Verify(v => v.AskAsync(It.IsAny<AgentGlobalVariableRequest>(), It.IsAny<AgentRequester>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_run_asks_to_set_a_global_variable_even_though_the_tool_is_the_same()
    {
        var result = await (await AsRunAsync()).SetGlobalVariable("tone", NewValue, _variables.Object, Ct);

        Assert.Equal(202, StatusOf(result));
        _variables.Verify(v => v.ChangeAsync(It.IsAny<AgentGlobalVariableRequest>(), It.IsAny<AgentRequester?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ---- change_loop_template ----

    private static AgentLoopTemplateRequest TemplateChange() => new() { BaseVersion = 3, Document = "{}", Rationale = "builds fail" };

    [Fact]
    public async Task Changing_a_loop_template_is_refused_under_Off_and_nothing_is_stored_or_saved()
    {
        var result = await (await AsGrantAsync(ActorPermissionState.Off)).ChangeLoopTemplate("Release", TemplateChange(), _templates.Object, Ct);

        Assert.Equal(403, StatusOf(result));
        _templates.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Changing_a_loop_template_under_Ask_creates_a_request_and_says_it_is_waiting()
    {
        var result = await (await AsGrantAsync(ActorPermissionState.Ask)).ChangeLoopTemplate("Release", TemplateChange(), _templates.Object, Ct);

        Assert.Equal(202, StatusOf(result));
        Assert.Contains("nothing was saved", Json(result).GetProperty("note").GetString());
        _templates.Verify(t => t.AskAsync(It.Is<AgentLoopTemplateRequest>(r => r.NameOrId == "Release"), It.IsAny<AgentRequester>(), It.IsAny<CancellationToken>()), Times.Once);
        _templates.Verify(t => t.ChangeAsync(It.IsAny<AgentLoopTemplateRequest>(), It.IsAny<AgentRequester?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Changing_a_loop_template_under_Allow_saves_the_next_version_at_once_and_asks_for_nothing()
    {
        var result = await (await AsGrantAsync(ActorPermissionState.Allow)).ChangeLoopTemplate("Release", TemplateChange(), _templates.Object, Ct);

        Assert.Equal(200, StatusOf(result));
        Assert.Equal(4, Json(result).GetProperty("version").GetInt32());
        _templates.Verify(t => t.ChangeAsync(It.IsAny<AgentLoopTemplateRequest>(), It.IsAny<AgentRequester?>(), It.IsAny<CancellationToken>()), Times.Once);
        _templates.Verify(t => t.AskAsync(It.IsAny<AgentLoopTemplateRequest>(), It.IsAny<AgentRequester>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_run_asks_to_change_a_loop_template_even_though_the_tool_is_the_same()
    {
        var result = await (await AsRunAsync()).ChangeLoopTemplate("Release", TemplateChange(), _templates.Object, Ct);

        Assert.Equal(202, StatusOf(result));
        _templates.Verify(t => t.ChangeAsync(It.IsAny<AgentLoopTemplateRequest>(), It.IsAny<AgentRequester?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ---- human_feedback_input ----

    private static HumanFeedbackInputRequest Answer() => new() { RunId = Guid.NewGuid(), Input = "yes" };

    [Fact]
    public async Task Answering_a_waiting_run_is_refused_under_Off_and_delivers_nothing()
    {
        var result = await (await AsGrantAsync(ActorPermissionState.Off)).HumanFeedbackInput(Item, Answer());

        Assert.Equal(403, StatusOf(result));
        _answers.VerifyNoOtherCalls();
        _manager.Verify(m => m.SubmitHumanFeedbackInputAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<WorkItemActor>()), Times.Never);
    }

    [Fact]
    public async Task Answering_a_waiting_run_under_Ask_creates_a_request_and_delivers_nothing()
    {
        var result = await (await AsGrantAsync(ActorPermissionState.Ask)).HumanFeedbackInput(Item, Answer());

        Assert.Equal(202, StatusOf(result));
        _answers.Verify(a => a.AskAsync(Item, "OnSuccess", "yes", It.IsAny<string>(), It.IsAny<AgentRequester>(), It.IsAny<CancellationToken>()), Times.Once);
        _manager.Verify(m => m.SubmitHumanFeedbackInputAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<WorkItemActor>()), Times.Never);
    }

    [Fact]
    public async Task The_rationale_an_answer_carries_is_the_one_the_person_deciding_reads_and_a_plain_note_stands_in_when_there_is_none()
    {
        var agent = await AsGrantAsync(ActorPermissionState.Ask);

        await agent.HumanFeedbackInput(Item, new HumanFeedbackInputRequest { RunId = Guid.NewGuid(), Input = "yes", Rationale = "The spec says so." });
        await agent.HumanFeedbackInput(Item, new HumanFeedbackInputRequest { RunId = Guid.NewGuid(), Input = "yes" });

        _answers.Verify(a => a.AskAsync(Item, "OnSuccess", "yes", "The spec says so.", It.IsAny<AgentRequester>(), It.IsAny<CancellationToken>()), Times.Once);
        _answers.Verify(a => a.AskAsync(Item, "OnSuccess", "yes", It.Is<string>(r => r.Contains("human feedback tools")), It.IsAny<AgentRequester>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Answering_a_waiting_run_under_Allow_delivers_the_answer_and_creates_no_request()
    {
        var result = await (await AsGrantAsync(ActorPermissionState.Allow)).HumanFeedbackInput(Item, Answer());

        Assert.IsType<OkResult>(result);
        _manager.Verify(m => m.SubmitHumanFeedbackInputAsync(Item, It.IsAny<Guid>(), "yes", It.IsAny<WorkItemActor>()), Times.Once);
        _answers.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_run_that_answers_always_creates_a_request()
    {
        var result = await (await AsRunAsync()).HumanFeedbackInput(Item, Answer());

        Assert.Equal(202, StatusOf(result));
        _manager.Verify(m => m.SubmitHumanFeedbackInputAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<WorkItemActor>()), Times.Never);
    }
}
