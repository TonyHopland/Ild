using Microsoft.EntityFrameworkCore;
using ILD.Core.Services.Implementations;
using ILD.Data;
using ILD.Tests.Fakes;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using Moq;

namespace ILD.Tests;

/// <summary>
/// The kinds of request that replaced the proposals (ADR-0048): what an AI can ask for, and what approving, rejecting,
/// a change under it and asking again each come to.
/// </summary>
public sealed class RequestKindsTests : IDisposable
{
    private const string Item = "WI-1";

    private readonly TestDb _db = new();
    private readonly RequestStore _store;
    private readonly GlobalVariableStore _variables;
    private readonly Mock<IWorkItemManager> _manager = new();
    private readonly Mock<ILoopTemplateManager> _templates = new();
    private readonly Mock<ILoopTemplateLookup> _lookup = new();
    private readonly Mock<IWorkItemNotifier> _notifier = new();
    private readonly RequestEvents _events;
    private readonly RequestService _service;
    private readonly RequestAsker _asker;
    private readonly AgentRequester _grant = new(null, null, Guid.NewGuid());

    public RequestKindsTests()
    {
        _store = new RequestStore(_db.Context);
        _variables = new GlobalVariableStore(_db.Context);
        _events = new RequestEvents(_store, _notifier.Object);
        _service = new RequestService(_store, _events, _manager.Object, new Mock<IIssueTracker>().Object, _variables, _templates.Object, _db.LoopRuns);
        var sessions = new Mock<IAgentSessionResolver>();
        sessions.Setup(s => s.StampAsync(It.IsAny<AgentRequester>())).ReturnsAsync((AgentRequester p) => new RequestStamp(p.RunId, p.ChatSessionId, p.GrantId, null, null));
        _asker = new RequestAsker(_service, sessions.Object, _db.LoopRuns);
    }

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<Request> StoredAsync(Guid id) => (await _store.GetAsync(id, Ct))!;

    // ---- global variable ----

    private GlobalVariableRequestService GlobalVariables(Microsoft.Extensions.Logging.ILogger<GlobalVariableRequestService>? logger = null)
    {
        var settings = new Mock<ISchedulerSettingsService>();
        settings.Setup(s => s.GetGlobalVariableMaxLengthAsync(It.IsAny<CancellationToken>())).ReturnsAsync(GlobalVariable.MaxValueLength);
        return new GlobalVariableRequestService(_asker, _events, _variables, settings.Object, logger);
    }

    private async Task<Request> AskVariableAsync(string name, string value, AgentRequester? proposer = null)
    {
        var result = await GlobalVariables().AskAsync(new AgentGlobalVariableRequest { Name = name, Value = value, Rationale = "why" }, proposer ?? _grant, Ct);
        Assert.Equal(GlobalVariableRequestOutcome.Created, result.Outcome);
        return result.Request!;
    }

    private async Task<GlobalVariable> SeedVariableAsync(string name, string value)
    {
        var variable = new GlobalVariable { Id = Guid.NewGuid(), Name = name, NormalizedName = GlobalVariable.Normalize(name), Value = value, UpdatedAt = DateTime.UtcNow.AddMinutes(-5) };
        await _variables.AddAsync(variable, Ct);
        return variable;
    }

    [Fact]
    public async Task A_global_variable_request_keeps_the_value_as_it_was_and_writes_nothing_until_approved()
    {
        var variable = await SeedVariableAsync("review_rules", "old");

        var request = await AskVariableAsync("review_rules", "new");

        Assert.Equal((RequestKinds.GlobalVariable, "globalVariable:REVIEW_RULES", RequestStates.Pending), (request.Kind, request.TargetKey, request.State));
        Assert.True(RequestPayloads.GlobalVariableSnapshot.Read(request.Snapshot!).Exists);
        Assert.Equal("old", (await _variables.GetAsync(variable.Id, Ct))!.Value);
    }

    [Fact]
    public async Task Approving_a_global_variable_request_writes_the_value_and_stales_the_others_for_it()
    {
        await SeedVariableAsync("review_rules", "old");
        var first = await AskVariableAsync("review_rules", "one");
        var other = await AskVariableAsync("review_rules", "two", new AgentRequester(null, Guid.NewGuid(), null));

        var decision = await _service.ApproveAsync(first.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Approved, decision.Outcome);
        Assert.Equal("one", (await _variables.GetByNameAsync("REVIEW_RULES", Ct))!.Value);
        Assert.Equal(RequestStates.Stale, (await StoredAsync(other.Id)).State);
    }

    [Fact]
    public async Task A_global_variable_written_on_the_page_stales_its_pending_requests_so_approving_one_is_refused()
    {
        var variable = await SeedVariableAsync("review_rules", "old");
        var request = await AskVariableAsync("review_rules", "new");
        // A person writes it on the page first; the write itself stales the request.
        variable.Value = "by a person";
        variable.UpdatedAt = DateTime.UtcNow;
        await _variables.UpdateAsync(variable, Ct);

        Assert.Equal(RequestStates.Stale, (await StoredAsync(request.Id)).State);
        var decision = await _service.ApproveAsync(request.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.NotPending, decision.Outcome);
        Assert.Equal("by a person", (await _variables.GetByNameAsync("REVIEW_RULES", Ct))!.Value);
    }

    [Fact]
    public async Task A_global_variable_changed_behind_the_request_refuses_the_approval_with_the_request_stale_and_keeps_the_newer_value()
    {
        var variable = await SeedVariableAsync("review_rules", "old");
        var request = await AskVariableAsync("review_rules", "new");
        // Written past the store, as a write that landed between reading the request and acting on it: nothing staled the request.
        await _db.Context.GlobalVariables.Where(g => g.Id == variable.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(g => g.Value, "by a person").SetProperty(g => g.UpdatedAt, DateTime.UtcNow), Ct);
        Assert.Equal(RequestStates.Pending, (await StoredAsync(request.Id)).State);

        var decision = await _service.ApproveAsync(request.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Stale, decision.Outcome);
        var stored = await StoredAsync(request.Id);
        Assert.Equal((RequestStates.Stale, "The variable changed after this was asked for, so nothing was written."), (stored.State, stored.FailureMessage));
        Assert.Equal("by a person", (await _variables.GetByNameAsync("REVIEW_RULES", Ct))!.Value);
    }

    [Fact]
    public async Task A_global_variable_request_for_a_name_no_variable_has_creates_it_on_approval_once()
    {
        var request = await AskVariableAsync("brand_new", "hello");
        Assert.False(RequestPayloads.GlobalVariableSnapshot.Read(request.Snapshot!).Exists);

        var decision = await _service.ApproveAsync(request.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Approved, decision.Outcome);
        Assert.Equal("hello", (await _variables.GetByNameAsync("BRAND_NEW", Ct))!.Value);
    }

    [Fact]
    public async Task A_global_variable_request_for_a_name_created_since_goes_stale_on_approval()
    {
        var request = await AskVariableAsync("brand_new", "hello");
        // Created past the store, so nothing staled the request before the approval.
        _db.Context.GlobalVariables.Add(new GlobalVariable { Id = Guid.NewGuid(), Name = "brand_new", NormalizedName = "BRAND_NEW", Value = "someone else", UpdatedAt = DateTime.UtcNow });
        await _db.Context.SaveChangesAsync(Ct);

        var decision = await _service.ApproveAsync(request.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Stale, decision.Outcome);
        Assert.Equal(RequestStates.Stale, (await StoredAsync(request.Id)).State);
        Assert.Equal("someone else", (await _variables.GetByNameAsync("BRAND_NEW", Ct))!.Value);
    }

    [Fact]
    public async Task Rejecting_a_global_variable_request_keeps_the_reason_and_the_value()
    {
        await SeedVariableAsync("review_rules", "old");
        var request = await AskVariableAsync("review_rules", "new");

        var decision = await _service.RejectAsync(request.Id, "Too vague.", TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Rejected, decision.Outcome);
        Assert.Equal(("Too vague.", RequestStates.Rejected), ((await StoredAsync(request.Id)).Reason, (await StoredAsync(request.Id)).State));
        Assert.Equal("old", (await _variables.GetByNameAsync("REVIEW_RULES", Ct))!.Value);
    }

    [Fact]
    public async Task Asking_again_for_the_same_variable_supersedes_the_earlier_global_variable_request()
    {
        var first = await AskVariableAsync("review_rules", "one");
        var second = await AskVariableAsync("review_rules", "two");

        var earlier = await StoredAsync(first.Id);
        Assert.Equal((RequestStates.Stale, Request.SupersededReason), (earlier.State, earlier.Reason));
        Assert.Equal(RequestStates.Pending, (await StoredAsync(second.Id)).State);
    }

    [Fact]
    public async Task A_global_variable_request_with_a_blank_rationale_or_a_bad_name_is_refused()
    {
        var blank = await GlobalVariables().AskAsync(new AgentGlobalVariableRequest { Name = "x", Value = "v", Rationale = " " }, _grant, Ct);
        var badName = await GlobalVariables().AskAsync(new AgentGlobalVariableRequest { Name = "1 bad", Value = "v", Rationale = "why" }, _grant, Ct);

        Assert.Equal((GlobalVariableRequestOutcome.Invalid, GlobalVariableRequestOutcome.Invalid), (blank.Outcome, badName.Outcome));
        Assert.Empty(_db.Context.Requests);
    }

    [Fact]
    public async Task Changing_a_global_variable_at_once_writes_the_value_creates_a_missing_one_and_stales_the_pending_requests_for_it()
    {
        await SeedVariableAsync("review_rules", "old");
        var pending = await AskVariableAsync("review_rules", "wanted");

        var changed = await GlobalVariables().ChangeAsync(new AgentGlobalVariableRequest { Name = "review_rules", Value = "now", Rationale = "why" }, _grant, Ct);
        var created = await GlobalVariables().ChangeAsync(new AgentGlobalVariableRequest { Name = "brand_new", Value = "hello", Rationale = "why" }, _grant, Ct);

        Assert.Equal((GlobalVariableRequestOutcome.Changed, "now"), (changed.Outcome, changed.Variable!.Value));
        Assert.Equal((GlobalVariableRequestOutcome.Changed, "hello"), (created.Outcome, (await _variables.GetByNameAsync("BRAND_NEW", Ct))!.Value));
        Assert.Equal(RequestStates.Stale, (await StoredAsync(pending.Id)).State);
        _notifier.Verify(n => n.RequestDecidedAsync(pending.Id, RequestKinds.GlobalVariable, It.IsAny<string?>(), RequestStates.Stale), Times.Once);
    }

    private sealed class CapturingLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception));
    }

    [Fact]
    public async Task Changing_a_global_variable_at_once_logs_who_changed_it_and_why()
    {
        await SeedVariableAsync("review_rules", "old");
        var log = new CapturingLogger<GlobalVariableRequestService>();

        await GlobalVariables(log).ChangeAsync(new AgentGlobalVariableRequest { Name = "review_rules", Value = "now", Rationale = "the tone was off" }, _grant, Ct);

        var line = Assert.Single(log.Lines);
        Assert.Contains("review_rules", line);
        Assert.Contains($"grant {_grant.GrantId}", line);
        Assert.Contains("the tone was off", line);
    }

    [Fact]
    public async Task Changing_a_global_variable_at_once_keeps_who_changed_it_and_why_as_an_approved_request_that_is_not_pending()
    {
        await SeedVariableAsync("review_rules", "old");

        await GlobalVariables().ChangeAsync(new AgentGlobalVariableRequest { Name = "review_rules", Value = "now", Rationale = "the tone was off" }, _grant, Ct);

        var kept = Assert.Single(await _store.ListAsync(new RequestQuery(Kind: RequestKinds.GlobalVariable), Ct));
        Assert.Equal((RequestStates.Approved, RequesterKinds.Grant, _grant.GrantId), (kept.State, kept.RequesterKind, kept.RequesterId));
        Assert.Equal("Changed directly (Allow)", kept.Outcome);
        Assert.True(DirectChange.IsDirect(kept.Outcome));
        Assert.Equal("the tone was off", RequestPayloads.GlobalVariable.Read(kept.Payload).Rationale);
        Assert.Empty(await _store.ListAsync(new RequestQuery(State: RequestStates.Pending), Ct));
        _notifier.Verify(n => n.RequestCreatedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task Changing_a_global_variable_at_once_keeps_the_rules_of_asking_and_writes_nothing_when_one_is_broken()
    {
        await SeedVariableAsync("review_rules", "old");

        var noValue = await GlobalVariables().ChangeAsync(new AgentGlobalVariableRequest { Name = "review_rules", Rationale = "why" }, _grant, Ct);
        var noRationale = await GlobalVariables().ChangeAsync(new AgentGlobalVariableRequest { Name = "review_rules", Value = "x" }, _grant, Ct);
        var badName = await GlobalVariables().ChangeAsync(new AgentGlobalVariableRequest { Name = "1 bad", Value = "x", Rationale = "why" }, _grant, Ct);

        Assert.All(new[] { noValue, noRationale, badName }, r => Assert.Equal(GlobalVariableRequestOutcome.Invalid, r.Outcome));
        Assert.Equal("old", (await _variables.GetByNameAsync("REVIEW_RULES", Ct))!.Value);
    }

    // ---- loop template ----

    private static LoopTemplate Template(string name = "Release Loop") => new() { Id = Guid.NewGuid(), Name = name };

    private LoopTemplateRequestService LoopTemplates(LoopTemplate template, int latestVersion)
    {
        _lookup.Setup(l => l.FindAsync(It.IsAny<string>())).ReturnsAsync(new LoopTemplateLookupResult(LoopTemplateLookupOutcome.Found, template));
        _templates.Setup(t => t.GetLatestDocumentAsync(template)).ReturnsAsync((latestVersion, "{}"));
        _templates.Setup(t => t.CheckProposedDocument(It.IsAny<string>()))
            .Returns((string document) => new ProposedLoopDocument(null, document, null, []));
        return new LoopTemplateRequestService(_asker, _events, _templates.Object, _lookup.Object);
    }

    private static AgentLoopTemplateRequest TemplateAsk(int baseVersion, string document = """{"name":"x"}""")
        => new() { NameOrId = "Release Loop", BaseVersion = baseVersion, Document = document, Rationale = "why" };

    [Fact]
    public async Task A_loop_template_request_against_the_latest_version_is_stored_with_the_document_and_the_version_it_was_made_against()
    {
        var template = Template();

        var result = await LoopTemplates(template, 3).AskAsync(TemplateAsk(3), _grant, Ct);

        Assert.Equal(LoopTemplateRequestOutcome.Created, result.Outcome);
        var stored = await StoredAsync(result.Request!.Id);
        Assert.Equal(($"loopTemplate:{template.Id}", 3), (stored.TargetKey, RequestPayloads.LoopTemplateSnapshot.Read(stored.Snapshot!).Version));
        Assert.Equal("""{"name":"x"}""", RequestPayloads.LoopTemplate.Read(stored.Payload).Document);
    }

    [Fact]
    public async Task A_loop_template_request_against_an_older_version_is_refused_with_the_latest_and_stores_nothing()
    {
        var result = await LoopTemplates(Template(), 4).AskAsync(TemplateAsk(3), _grant, Ct);

        Assert.Equal((LoopTemplateRequestOutcome.NotLatest, 4), (result.Outcome, result.LatestVersion));
        Assert.Empty(_db.Context.Requests);
    }

    [Fact]
    public async Task Approving_a_loop_template_request_saves_the_stored_document_as_the_next_version_and_keeps_the_outcome()
    {
        var template = Template();
        var request = (await LoopTemplates(template, 3).AskAsync(TemplateAsk(3), _grant, Ct)).Request!;
        _templates.Setup(t => t.SaveRequestAsync(It.Is<Request>(r => r.Id == request.Id)))
            .ReturnsAsync(new LoopTemplateVersionSave(LoopTemplateVersionSaveOutcome.Saved, 4, null, []));

        var decision = await _service.ApproveAsync(request.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Approved, decision.Outcome);
        Assert.Equal("version 4", (await StoredAsync(request.Id)).Outcome);
    }

    [Fact]
    public async Task A_loop_template_that_got_a_newer_version_makes_approving_its_request_stale()
    {
        var request = (await LoopTemplates(Template(), 3).AskAsync(TemplateAsk(3), _grant, Ct)).Request!;
        _templates.Setup(t => t.SaveRequestAsync(It.IsAny<Request>()))
            .ReturnsAsync(new LoopTemplateVersionSave(LoopTemplateVersionSaveOutcome.Conflict, null, null, []));

        var decision = await _service.ApproveAsync(request.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Stale, decision.Outcome);
        Assert.Contains("newer version", (await StoredAsync(request.Id)).FailureMessage);
    }

    [Fact]
    public async Task Rejecting_a_loop_template_request_saves_nothing()
    {
        var request = (await LoopTemplates(Template(), 3).AskAsync(TemplateAsk(3), _grant, Ct)).Request!;

        var decision = await _service.RejectAsync(request.Id, "Keep one job.", TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Rejected, decision.Outcome);
        _templates.Verify(t => t.SaveRequestAsync(It.IsAny<Request>()), Times.Never);
    }

    [Fact]
    public async Task Asking_again_for_the_same_template_supersedes_the_earlier_loop_template_request()
    {
        var service = LoopTemplates(Template(), 3);
        var first = (await service.AskAsync(TemplateAsk(3), _grant, Ct)).Request!;
        var second = (await service.AskAsync(TemplateAsk(3, """{"name":"y"}"""), _grant, Ct)).Request!;

        Assert.Equal((RequestStates.Stale, Request.SupersededReason), ((await StoredAsync(first.Id)).State, (await StoredAsync(first.Id)).Reason));
        Assert.Equal(RequestStates.Pending, (await StoredAsync(second.Id)).State);
    }

    // ---- loop template saves through the store ----

    private async Task<(LoopTemplate Template, Request Pending)> SavedTemplateWithRequestAsync()
    {
        var template = Template();
        _db.Context.LoopTemplates.Add(template);
        _db.Context.LoopTemplateVersions.Add(new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1, CreatedAt = DateTime.UtcNow });
        await _db.Context.SaveChangesAsync(Ct);
        var created = await _service.CreateAsync(new NewRequest(
            RequestKinds.LoopTemplate, null, RequestTargets.LoopTemplate(template.Id),
            new RequestPayloads.LoopTemplate(template.Id, 1, "{}", null, "why").ToJson(), new RequestPayloads.LoopTemplateSnapshot(1).ToJson(),
            RequesterKinds.Grant, Guid.NewGuid(), null), Ct);
        return (template, created.Request!);
    }

    private LoopTemplateVersionWrite WriteOf(LoopTemplate template)
        => new(template.Id, template.Name, "", ILD.Data.Enums.RecoveryPolicy.AutoResume,
            new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, CreatedAt = DateTime.UtcNow }, [], [], "{}");

    [Fact]
    public async Task A_save_made_from_a_request_approves_it_in_the_same_transaction_and_stales_the_other_requests()
    {
        var (template, pending) = await SavedTemplateWithRequestAsync();
        var other = (await _service.CreateAsync(new NewRequest(
            RequestKinds.LoopTemplate, null, RequestTargets.LoopTemplate(template.Id),
            new RequestPayloads.LoopTemplate(template.Id, 1, "{}", null, "why").ToJson(), new RequestPayloads.LoopTemplateSnapshot(1).ToJson(),
            RequesterKinds.Grant, Guid.NewGuid(), null), Ct)).Request!;
        var store = new LoopTemplateStore(_db.Context);

        var saved = await store.AddVersionAsync(WriteOf(template), new LoopTemplateRequestSave(pending.Id, "ada"), Ct);

        Assert.Equal((LoopTemplateVersionSaveOutcome.Saved, 2), (saved.Outcome, saved.VersionNumber));
        Assert.Equal(pending.Id, saved.Approved!.Id);
        Assert.Equal((RequestStates.Approved, "ada", DeciderKinds.Human, "version 2"), (saved.Approved.State, saved.Approved.DecidedBy, saved.Approved.DecidedByKind, saved.Approved.Outcome));
        var approved = await StoredAsync(pending.Id);
        Assert.Equal((RequestStates.Approved, "ada", "version 2"), (approved.State, approved.DecidedBy, approved.Outcome));
        Assert.Equal(RequestStates.Stale, (await StoredAsync(other.Id)).State);
        Assert.Contains(other.Id, saved.Staled.Select(r => r.Id));
    }

    [Fact]
    public async Task A_save_made_from_a_request_that_is_no_longer_pending_saves_and_approves_nothing()
    {
        var (template, pending) = await SavedTemplateWithRequestAsync();
        await _store.RejectAsync(pending.Id, "no", "ada", Ct);

        var saved = await new LoopTemplateStore(_db.Context).AddVersionAsync(WriteOf(template), new LoopTemplateRequestSave(pending.Id, "ada"), Ct);

        Assert.Equal((LoopTemplateVersionSaveOutcome.Saved, null), (saved.Outcome, saved.Approved));
        Assert.Equal(RequestStates.Rejected, (await StoredAsync(pending.Id)).State);
    }

    [Fact]
    public async Task A_save_claimed_by_a_generic_approval_refuses_a_template_that_moved_past_the_requests_version()
    {
        var (template, pending) = await SavedTemplateWithRequestAsync();
        var store = new LoopTemplateStore(_db.Context);
        await store.AddVersionAsync(WriteOf(template), null, Ct);

        var saved = await store.SaveClaimedAsync(WriteOf(template), 1, Ct);

        Assert.Equal(LoopTemplateVersionSaveOutcome.Conflict, saved.Outcome);
        Assert.Equal(RequestStates.Stale, (await StoredAsync(pending.Id)).State);
    }

    [Fact]
    public async Task Changing_a_loop_template_at_once_saves_the_next_version_and_stales_the_pending_requests_it_left_behind()
    {
        var template = Template();
        var service = LoopTemplates(template, 3);
        var pending = (await service.AskAsync(TemplateAsk(3), _grant, Ct)).Request!;
        var staled = new Request { Id = pending.Id, Kind = RequestKinds.LoopTemplate, State = RequestStates.Stale, WorkItemId = null };
        _templates.Setup(t => t.SaveRequestAsync(It.IsAny<Request>()))
            .ReturnsAsync(new LoopTemplateVersionSave(LoopTemplateVersionSaveOutcome.Saved, 4, null, [staled]));

        var result = await service.ChangeAsync(TemplateAsk(3), _grant, Ct);

        Assert.Equal((LoopTemplateRequestOutcome.Changed, template.Id, 4), (result.Outcome, result.TemplateId, result.Version));
        _notifier.Verify(n => n.RequestDecidedAsync(pending.Id, RequestKinds.LoopTemplate, It.IsAny<string?>(), RequestStates.Stale), Times.Once);
    }

    [Fact]
    public async Task Changing_a_loop_template_at_once_keeps_who_saved_it_and_why_as_an_approved_request_that_is_not_pending()
    {
        var template = Template();
        var service = LoopTemplates(template, 3);
        _templates.Setup(t => t.SaveRequestAsync(It.IsAny<Request>()))
            .ReturnsAsync(new LoopTemplateVersionSave(LoopTemplateVersionSaveOutcome.Saved, 4, null, []));

        await service.ChangeAsync(TemplateAsk(3), _grant, Ct);

        var kept = Assert.Single(await _store.ListAsync(new RequestQuery(Kind: RequestKinds.LoopTemplate), Ct));
        Assert.Equal((RequestStates.Approved, RequesterKinds.Grant, _grant.GrantId), (kept.State, kept.RequesterKind, kept.RequesterId));
        Assert.Equal("version 4, changed directly (Allow)", kept.Outcome);
        Assert.Equal((4, false), LoopTemplateOutcome.Parse(kept.Outcome));
        Assert.True(DirectChange.IsDirect(kept.Outcome));
        Assert.False(DirectChange.IsDirect(LoopTemplateOutcome.Format(4, editedBeforeSave: true)));
        Assert.Equal(TemplateAsk(3).Rationale, RequestPayloads.LoopTemplate.Read(kept.Payload).Rationale);
        Assert.Empty(await _store.ListAsync(new RequestQuery(State: RequestStates.Pending), Ct));
    }

    [Fact]
    public async Task Changing_a_loop_template_at_once_against_an_older_version_saves_nothing_and_names_the_latest()
    {
        var service = LoopTemplates(Template(), 4);
        _templates.Setup(t => t.SaveRequestAsync(It.IsAny<Request>()))
            .ReturnsAsync(new LoopTemplateVersionSave(LoopTemplateVersionSaveOutcome.Conflict, null, null, []));

        var result = await service.ChangeAsync(TemplateAsk(3), _grant, Ct);

        Assert.Equal((LoopTemplateRequestOutcome.NotLatest, 4), (result.Outcome, result.LatestVersion));
        Assert.Empty(_db.Context.Requests);
    }

    // ---- human input (answerRun) ----

    private (HumanInputRequestService Service, Guid RunId, Guid VisitId) ParkedRun(bool wireFailure = true)
    {
        var template = Template("hil");
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1, CreatedAt = DateTime.UtcNow };
        var node = new LoopNode { Id = Guid.NewGuid(), LoopTemplateVersionId = version.Id, NodeType = ILD.Data.Enums.NodeType.Human, Label = "Review", CreatedAt = DateTime.UtcNow };
        var run = new LoopRun
        {
            Id = Guid.NewGuid(), WorkItemId = Item, LoopTemplateVersionId = version.Id, Status = ILD.Data.Enums.LoopRunStatus.WaitingHuman,
            RecoveryPolicy = ILD.Data.Enums.RecoveryPolicy.AutoResume, HumanFeedbackReason = ILD.Data.Enums.HumanFeedbackReasons.HumanInputNeeded, CurrentNodeId = node.Id,
        };
        var visit = new LoopRunNode
        {
            Id = Guid.NewGuid(), LoopRunId = run.Id, LoopNodeId = node.Id, Status = ILD.Data.Enums.LoopRunNodeStatus.WaitingHuman, CreatedAt = DateTime.UtcNow,
        };
        _db.Context.LoopTemplates.Add(template);
        _db.Context.LoopTemplateVersions.Add(version);
        _db.Context.LoopNodes.Add(node);
        _db.Context.LoopRuns.Add(run);
        _db.Context.LoopRunNodes.Add(visit);
        var cleanup = new LoopNode { Id = Guid.NewGuid(), LoopTemplateVersionId = version.Id, NodeType = ILD.Data.Enums.NodeType.Cleanup, Label = "Cleanup", CreatedAt = DateTime.UtcNow };
        _db.Context.LoopNodes.Add(cleanup);
        _db.Context.LoopNodeEdges.Add(
            new LoopNodeEdge { Id = Guid.NewGuid(), SourceNodeId = node.Id, TargetNodeId = cleanup.Id, EdgeType = ILD.Data.Enums.EdgeType.OnSuccess });
        if (wireFailure)
            _db.Context.LoopNodeEdges.Add(new LoopNodeEdge { Id = Guid.NewGuid(), SourceNodeId = node.Id, TargetNodeId = cleanup.Id, EdgeType = ILD.Data.Enums.EdgeType.OnFailure });
        _db.Context.SaveChanges();
        _manager.Setup(m => m.GetWorkItemAsync(Item)).ReturnsAsync(new WorkItemView { Id = Item, Title = "t" });
        return (new HumanInputRequestService(_asker, _db.LoopRuns, _manager.Object), run.Id, visit.Id);
    }

    [Fact]
    public async Task A_human_input_request_is_pinned_to_the_visit_that_waits_and_delivers_the_answer_to_it_on_approval()
    {
        var (service, runId, visitId) = ParkedRun();
        var result = await service.AskAsync(Item, "OnSuccess", "go on", "why", new AgentRequester(runId, null, null), Ct);
        Assert.Equal(HumanInputRequestOutcome.Created, result.Outcome);
        var payload = RequestPayloads.AnswerRun.Read(result.Request!.Payload);
        Assert.Equal((runId, visitId, "OnSuccess"), (payload.RunId, payload.RunNodeId, payload.Output));
        _manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync(Item, runId, visitId, "OnSuccess", "go on")).ReturnsAsync(true);

        var decision = await _service.ApproveAsync(result.Request.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Approved, decision.Outcome);
        _manager.Verify(m => m.SubmitHumanFeedbackAnswerAsync(Item, runId, visitId, "OnSuccess", "go on"), Times.Once);
    }

    [Fact]
    public async Task A_human_input_request_whose_visit_is_closed_goes_stale_and_sends_nothing()
    {
        var (service, runId, visitId) = ParkedRun();
        var request = (await service.AskAsync(Item, "OnSuccess", "go on", "why", new AgentRequester(runId, null, null), Ct)).Request!;
        _manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync(Item, runId, visitId, "OnSuccess", "go on")).ThrowsAsync(new HumanFeedbackRefusedException("not waiting"));

        var decision = await _service.ApproveAsync(request.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Stale, decision.Outcome);
        Assert.Contains("no longer open", (await StoredAsync(request.Id)).FailureMessage);
    }

    [Fact]
    public async Task A_human_input_request_for_an_item_that_is_not_parked_or_an_output_the_node_lacks_is_refused()
    {
        var (service, runId, _) = ParkedRun();

        var lacks = await service.AskAsync(Item, "Nonsense", "", "why", new AgentRequester(runId, null, null), Ct);
        _manager.Setup(m => m.GetWorkItemAsync("WI-9")).ReturnsAsync(new WorkItemView { Id = "WI-9", Title = "t" });
        var notParked = await service.AskAsync("WI-9", "OnSuccess", "", "why", new AgentRequester(runId, null, null), Ct);
        var unknown = await service.AskAsync("WI-404", "OnSuccess", "", "why", new AgentRequester(runId, null, null), Ct);

        Assert.Equal((HumanInputRequestOutcome.OutputNotOffered, HumanInputRequestOutcome.NotParked, HumanInputRequestOutcome.NotFound),
            (lacks.Outcome, notParked.Outcome, unknown.Outcome));
        Assert.Contains("OnSuccess", lacks.OfferedOutputs!);
        Assert.Empty(_db.Context.Requests);
    }

    [Fact]
    public async Task A_run_offers_only_the_outputs_the_parked_node_has_wired_and_an_answer_naming_another_is_refused()
    {
        var (service, runId, _) = ParkedRun(wireFailure: false);

        var wired = await service.AskAsync(Item, "OnSuccess", "go on", "why", new AgentRequester(runId, null, null), Ct);
        var unwired = await service.AskAsync(Item, "OnFailure", "stop", "why", new AgentRequester(runId, null, null), Ct);

        Assert.Equal((HumanInputRequestOutcome.Created, HumanInputRequestOutcome.OutputNotOffered), (wired.Outcome, unwired.Outcome));
        Assert.Equal(["OnSuccess"], unwired.OfferedOutputs!);
        Assert.Single(_db.Context.Requests);
    }

    [Fact]
    public async Task Rejecting_a_human_input_request_sends_nothing_and_asking_again_supersedes_it()
    {
        var (service, runId, _) = ParkedRun();
        var proposer = new AgentRequester(runId, null, null);
        var first = (await service.AskAsync(Item, "OnSuccess", "a", "why", proposer, Ct)).Request!;
        var second = (await service.AskAsync(Item, "OnFailure", "b", "why", proposer, Ct)).Request!;

        Assert.Equal((RequestStates.Stale, Request.SupersededReason), ((await StoredAsync(first.Id)).State, (await StoredAsync(first.Id)).Reason));
        var decision = await _service.RejectAsync(second.Id, "No.", TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Rejected, decision.Outcome);
        _manager.Verify(m => m.SubmitHumanFeedbackAnswerAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task A_second_visit_of_the_node_is_not_the_visit_an_earlier_request_was_pinned_to()
    {
        var (service, runId, firstVisit) = ParkedRun();
        var request = (await service.AskAsync(Item, "OnSuccess", "go", "why", new AgentRequester(runId, null, null), Ct)).Request!;
        // The run moved on and parked at the node again: the manager only accepts answers for the visit that waits now.
        _manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync(Item, runId, firstVisit, "OnSuccess", "go")).ReturnsAsync(false);

        var decision = await _service.ApproveAsync(request.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Stale, decision.Outcome);
        Assert.Equal(firstVisit, RequestPayloads.AnswerRun.Read(request.Payload).RunNodeId);
    }

    // ---- work item edit ----

    private async Task<Request> AskEditAsync(AgentRequester? proposer = null, string? title = "Retitled", List<string>? add = null, List<string>? remove = null, params string[] dependsOn)
    {
        _manager.Setup(m => m.GetWorkItemAsync(Item)).ReturnsAsync(new WorkItemView { Id = Item, Title = "Old", Description = "d", Tags = [] });
        _manager.Setup(m => m.GetDependenciesAsync(Item)).ReturnsAsync(dependsOn.Select(d => new WorkItemView { Id = d, Title = d }).ToList());
        var service = new WorkItemEditRequestService(_manager.Object, _asker, NoIssueLinks.Instance);
        var result = await service.AskAsync(
            Item, new AgentWorkItemEditRequest { Title = title, AddDependencies = add, RemoveDependencies = remove, Rationale = "clearer" }, proposer ?? _grant, Ct);
        Assert.Equal(WorkItemEditRequestOutcome.Created, result.Outcome);
        return result.Request!;
    }

    [Fact]
    public async Task A_work_item_edit_request_keeps_the_item_as_it_was_and_applies_through_the_conditional_update_on_approval()
    {
        var request = await AskEditAsync();
        var snapshot = RequestPayloads.WorkItemEditSnapshot.Read(request.Snapshot!);
        Assert.Equal(("Old", $"workItemEdit:{Item}"), (snapshot.Title, request.TargetKey));
        _manager.Setup(m => m.ApplyEditAsync(It.IsAny<WorkItemActor>(), Item, It.IsAny<RequestPayloads.WorkItemEdit>(), It.IsAny<RequestPayloads.WorkItemEditSnapshot>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkItemEditResult(WorkItemEditOutcome.Applied, null));

        var decision = await _service.ApproveAsync(request.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Approved, decision.Outcome);
        _manager.Verify(m => m.ApplyEditAsync(
            It.Is<WorkItemActor>(a => a.Detail!.Contains(request.Id.ToString())), Item,
            It.Is<RequestPayloads.WorkItemEdit>(e => e.Title == "Retitled"), It.Is<RequestPayloads.WorkItemEditSnapshot>(s => s.Title == "Old"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_work_item_edit_that_conflicts_with_what_the_item_holds_now_goes_stale_and_the_other_pending_edits_stay()
    {
        var request = await AskEditAsync();
        var other = await AskEditAsync(new AgentRequester(null, Guid.NewGuid(), null));
        _manager.Setup(m => m.ApplyEditAsync(It.IsAny<WorkItemActor>(), Item, It.IsAny<RequestPayloads.WorkItemEdit>(), It.IsAny<RequestPayloads.WorkItemEditSnapshot>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkItemEditResult(WorkItemEditOutcome.Conflict, "The work item changed after this was asked for, so nothing was applied."));

        var decision = await _service.ApproveAsync(request.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Stale, decision.Outcome);
        Assert.Equal(RequestStates.Stale, (await StoredAsync(request.Id)).State);
        Assert.Equal(RequestStates.Pending, (await StoredAsync(other.Id)).State);
    }

    [Fact]
    public async Task A_work_item_edit_the_server_cannot_be_asked_about_stays_pending_to_be_approved_again()
    {
        var request = await AskEditAsync();
        _manager.Setup(m => m.ApplyEditAsync(It.IsAny<WorkItemActor>(), Item, It.IsAny<RequestPayloads.WorkItemEdit>(), It.IsAny<RequestPayloads.WorkItemEditSnapshot>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("down"));

        var decision = await _service.ApproveAsync(request.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.StillPending, decision.Outcome);
        Assert.Equal(RequestStates.Pending, (await StoredAsync(request.Id)).State);
    }

    [Fact]
    public async Task An_edit_refused_by_a_rule_stays_pending_with_the_reason()
    {
        var request = await AskEditAsync();
        _manager.Setup(m => m.ApplyEditAsync(It.IsAny<WorkItemActor>(), Item, It.IsAny<RequestPayloads.WorkItemEdit>(), It.IsAny<RequestPayloads.WorkItemEditSnapshot>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkItemEditResult(WorkItemEditOutcome.Refused, "That would close a dependency cycle."));

        var decision = await _service.ApproveAsync(request.Id, TestActors.Human, Ct);

        Assert.Equal((RequestDecisionOutcome.StillPending, "That would close a dependency cycle."), (decision.Outcome, decision.Error));
    }

    [Fact]
    public async Task Rejecting_a_work_item_edit_applies_nothing_and_asking_again_supersedes_the_earlier_edit()
    {
        var first = await AskEditAsync(title: "One");
        var second = await AskEditAsync(title: "Two");

        Assert.Equal((RequestStates.Stale, Request.SupersededReason), ((await StoredAsync(first.Id)).State, (await StoredAsync(first.Id)).Reason));
        var decision = await _service.RejectAsync(second.Id, "No.", TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Rejected, decision.Outcome);
        _manager.Verify(m => m.ApplyEditAsync(It.IsAny<WorkItemActor>(), It.IsAny<string>(), It.IsAny<RequestPayloads.WorkItemEdit>(), It.IsAny<RequestPayloads.WorkItemEditSnapshot>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_dependency_edit_snapshots_the_dependency_set_so_a_change_to_it_can_be_noticed()
    {
        var request = await AskEditAsync(title: null, remove: ["WI-2"], dependsOn: "WI-2");

        Assert.Equal(["WI-2"], RequestPayloads.WorkItemEditSnapshot.Read(request.Snapshot!).Dependencies);
    }
}
