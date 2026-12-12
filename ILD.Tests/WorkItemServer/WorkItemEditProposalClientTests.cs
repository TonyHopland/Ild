using System.Data.Common;
using ILD.Core.Services.Remote;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace ILD.Tests.WorkItemServer;

/// <summary>
/// Work item edit proposals end to end through the typed client and the live
/// WorkItem server: the server owns the proposal rows and the one atomic
/// compare-and-apply, and the client is what turns its answers (a 409 for a
/// stale or already-decided proposal, a 404 for a proposal of another item)
/// into outcomes ILD can tell apart. ILD's own tests run against a fake client,
/// so this is the only place the two halves of the contract meet.
/// </summary>
public sealed class WorkItemEditProposalClientTests : IClassFixture<WorkItemEditProposalClientTests.Server>
{
    private const string ApiKey = "edit-proposals-test-key";

    public sealed class Server : WorkItemServerFactory
    {
        public Server() : this(new HumanEditBeforeWorkItemWrite()) { }

        private Server(HumanEditBeforeWorkItemWrite humanEdit) : base(ApiKey, humanEdit) => HumanEdit = humanEdit;

        public HumanEditBeforeWorkItemWrite HumanEdit { get; }
    }

    private readonly HumanEditBeforeWorkItemWrite _humanEdit;
    private readonly WorkItemServerClient _client;
    private readonly WorkItemServerOptions _opts = new() { BaseUrl = "http://localhost", ApiKey = ApiKey };

    public WorkItemEditProposalClientTests(Server server)
    {
        _humanEdit = server.HumanEdit;
        _humanEdit.Reset();
        _client = new WorkItemServerClient(server.KeyedClient());
    }

    private async Task<RemoteWorkItem> CreateItemAsync(string title = "Old backlog item") =>
        await _client.CreateAsync(_opts, new RemoteCreateWorkItemRequest
        {
            Title = title,
            Description = "The original description.",
            Tags = new[] { "legacy-tag", "HIL" },
            BranchNameOverride = "feature/original",
            BaseBranchOverride = "develop",
        }, TestActors.Human);

    private async Task<RemoteWorkItemEditProposal> ProposeAsync(string workItemId, RemoteCreateEditProposalRequest request)
    {
        var result = await _client.CreateEditProposalAsync(_opts, workItemId, request, TestActors.Human);
        Assert.Equal(EditProposalCreateOutcome.Created, result.Outcome);
        return result.Proposal!;
    }

    private async Task<RemoteWorkItemEditProposal> ReadProposalAsync(string workItemId, Guid proposalId)
        => Assert.Single((await _client.ListEditProposalsAsync(_opts, workItemId))!, p => p.Id == proposalId);

    private static void AssertFieldsEqual(RemoteWorkItem item, string title, string? description, string[] tags, string? branch, string? baseBranch)
    {
        Assert.Equal(title, item.Title);
        Assert.Equal(description, item.Description);
        Assert.Equal(tags, item.Tags);
        Assert.Equal(branch, item.BranchNameOverride);
        Assert.Equal(baseBranch, item.BaseBranchOverride);
    }

    [Fact]
    public async Task Approving_a_proposal_to_continue_an_existing_branch_sets_the_flag_and_records_it_in_history()
    {
        var item = await CreateItemAsync();
        Assert.False(item.UseExistingBranch);

        var proposal = await ProposeAsync(item.Id, new RemoteCreateEditProposalRequest
        {
            UseExistingBranch = true,
            Rationale = "The branch is already pushed.",
        });

        Assert.True(proposal.Proposed.UseExistingBranch);
        Assert.False(proposal.Snapshot.UseExistingBranch);
        Assert.False((await _client.GetAsync(_opts, item.Id, TestContext.Current.CancellationToken))!.UseExistingBranch);

        var approved = await _client.ApproveEditProposalAsync(_opts, item.Id, proposal.Id, TestActors.Human, TestContext.Current.CancellationToken);

        Assert.Equal(EditProposalDecisionOutcome.Applied, approved.Outcome);
        Assert.True((await _client.GetAsync(_opts, item.Id, TestContext.Current.CancellationToken))!.UseExistingBranch);
        var change = (await _client.GetHistoryAsync(_opts, item.Id, TestContext.Current.CancellationToken))!
            .First(e => e.Field == "useExistingBranch");
        Assert.Equal("true", change.NewValue);
    }

    [Fact]
    public async Task Approving_a_proposal_that_clears_the_branch_name_clears_the_flag_too()
    {
        var created = await _client.CreateAsync(_opts, new RemoteCreateWorkItemRequest
        {
            Title = "Continues Planning",
            BranchNameOverride = "Planning",
            UseExistingBranch = true,
        }, TestActors.Human, TestContext.Current.CancellationToken);
        Assert.True(created.UseExistingBranch);

        var proposal = await ProposeAsync(created.Id, new RemoteCreateEditProposalRequest { BranchNameOverride = "" });
        var approved = await _client.ApproveEditProposalAsync(_opts, created.Id, proposal.Id, TestActors.Human, TestContext.Current.CancellationToken);

        Assert.Equal(EditProposalDecisionOutcome.Applied, approved.Outcome);
        var stored = (await _client.GetAsync(_opts, created.Id, TestContext.Current.CancellationToken))!;
        Assert.Null(stored.BranchNameOverride);
        Assert.False(stored.UseExistingBranch);
        var history = (await _client.GetHistoryAsync(_opts, created.Id, TestContext.Current.CancellationToken))!;
        Assert.Equal("false", history.First(e => e.Field == "useExistingBranch").NewValue);
    }

    private const string Linked = "https://github.com/o/tracker/issues/12";
    private const string Other = "https://github.com/o/tracker/issues/13";

    private async Task<RemoteWorkItem> CreateLinkedItemAsync() =>
        await _client.CreateAsync(_opts, new RemoteCreateWorkItemRequest { Title = "Linked item", LinkedIssueUrl = Linked }, TestActors.Human, TestContext.Current.CancellationToken);

    [Fact]
    public async Task A_work_item_keeps_its_linked_issue_and_every_change_of_it_is_a_history_entry()
    {
        var ct = TestContext.Current.CancellationToken;
        var item = await CreateLinkedItemAsync();
        Assert.Equal(Linked, item.LinkedIssueUrl);

        await _client.UpdateAsync(_opts, item.Id, new RemoteUpdateWorkItemRequest { Title = "Renamed" }, TestActors.Human, ct);
        Assert.Equal(Linked, (await _client.GetAsync(_opts, item.Id, ct))!.LinkedIssueUrl);

        await _client.UpdateAsync(_opts, item.Id, new RemoteUpdateWorkItemRequest { LinkedIssueUrl = "  " + Other + " " }, TestActors.Human, ct);
        Assert.Equal(Other, (await _client.GetAsync(_opts, item.Id, ct))!.LinkedIssueUrl);

        await _client.UpdateAsync(_opts, item.Id, new RemoteUpdateWorkItemRequest { LinkedIssueUrl = "" }, TestActors.Human, ct);
        Assert.Null((await _client.GetAsync(_opts, item.Id, ct))!.LinkedIssueUrl);

        var changes = (await _client.GetHistoryAsync(_opts, item.Id, ct))!.Where(e => e.Field == "linkedIssueUrl").OrderBy(e => e.Timestamp).ToList();
        Assert.Equal([Linked, Other, null], changes.Select(e => e.NewValue));
        Assert.Equal([null, Linked, Other], changes.Select(e => e.OldValue));
    }

    [Fact]
    public async Task A_proposal_that_only_changes_the_link_is_accepted_and_applies_with_a_history_entry()
    {
        var ct = TestContext.Current.CancellationToken;
        var item = await CreateLinkedItemAsync();

        var proposal = await ProposeAsync(item.Id, new RemoteCreateEditProposalRequest { LinkedIssueUrl = Other, Rationale = "Moved to the new issue." });

        Assert.Equal((Other, Linked), (proposal.Proposed.LinkedIssueUrl, proposal.Snapshot.LinkedIssueUrl));
        Assert.Equal(Linked, (await _client.GetAsync(_opts, item.Id, ct))!.LinkedIssueUrl);

        var approved = await _client.ApproveEditProposalAsync(_opts, item.Id, proposal.Id, TestActors.Human, ct);

        Assert.Equal(EditProposalDecisionOutcome.Applied, approved.Outcome);
        Assert.Equal(Other, approved.WorkItem!.LinkedIssueUrl);
        var change = (await _client.GetHistoryAsync(_opts, item.Id, ct))!.First(e => e.Field == "linkedIssueUrl");
        Assert.Equal((Other, Linked, "Moved to the new issue."), (change.NewValue, change.OldValue, change.Reason));
    }

    [Fact]
    public async Task A_proposal_with_a_blank_link_removes_it_along_with_the_other_fields_it_carries()
    {
        var ct = TestContext.Current.CancellationToken;
        var item = await CreateLinkedItemAsync();
        var proposal = await ProposeAsync(item.Id, new RemoteCreateEditProposalRequest { LinkedIssueUrl = "", Title = "Retitled" });

        var approved = await _client.ApproveEditProposalAsync(_opts, item.Id, proposal.Id, TestActors.Human, ct);

        Assert.Equal(EditProposalDecisionOutcome.Applied, approved.Outcome);
        var stored = (await _client.GetAsync(_opts, item.Id, ct))!;
        Assert.Equal(("Retitled", null), (stored.Title, stored.LinkedIssueUrl));
    }

    [Fact]
    public async Task A_link_a_human_changed_since_the_proposal_makes_it_stale_and_applies_none_of_its_fields()
    {
        var ct = TestContext.Current.CancellationToken;
        var item = await CreateLinkedItemAsync();
        var proposal = await ProposeAsync(item.Id, new RemoteCreateEditProposalRequest { LinkedIssueUrl = Other, Title = "Retitled" });
        await _client.UpdateAsync(_opts, item.Id, new RemoteUpdateWorkItemRequest { LinkedIssueUrl = "https://github.com/o/tracker/issues/99" }, TestActors.Human, ct);

        var approved = await _client.ApproveEditProposalAsync(_opts, item.Id, proposal.Id, TestActors.Human, ct);

        Assert.Equal(EditProposalDecisionOutcome.Stale, approved.Outcome);
        var stored = (await _client.GetAsync(_opts, item.Id, ct))!;
        Assert.Equal(("Linked item", "https://github.com/o/tracker/issues/99"), (stored.Title, stored.LinkedIssueUrl));
    }

    [Fact]
    public async Task A_proposal_that_leaves_the_link_out_still_goes_stale_when_a_human_changes_the_link()
    {
        var ct = TestContext.Current.CancellationToken;
        var item = await CreateLinkedItemAsync();
        var proposal = await ProposeAsync(item.Id, new RemoteCreateEditProposalRequest { Title = "Retitled" });
        await _client.UpdateAsync(_opts, item.Id, new RemoteUpdateWorkItemRequest { LinkedIssueUrl = Other }, TestActors.Human, ct);

        var approved = await _client.ApproveEditProposalAsync(_opts, item.Id, proposal.Id, TestActors.Human, ct);

        Assert.Equal(EditProposalDecisionOutcome.Stale, approved.Outcome);
        Assert.Equal("Linked item", (await _client.GetAsync(_opts, item.Id, ct))!.Title);
    }

    [Fact]
    public async Task A_proposed_link_longer_than_the_server_stores_is_refused()
    {
        var item = await CreateLinkedItemAsync();

        var result = await _client.CreateEditProposalAsync(
            _opts, item.Id, new RemoteCreateEditProposalRequest { LinkedIssueUrl = "https://github.com/o/t/issues/" + new string('1', 2100) }, TestActors.Human, TestContext.Current.CancellationToken);

        Assert.Equal(EditProposalCreateOutcome.Invalid, result.Outcome);
    }

    [Fact]
    public async Task A_proposal_with_nothing_in_it_is_refused()
    {
        var item = await CreateLinkedItemAsync();

        var result = await _client.CreateEditProposalAsync(_opts, item.Id, new RemoteCreateEditProposalRequest(), TestActors.Human, TestContext.Current.CancellationToken);

        Assert.Equal(EditProposalCreateOutcome.Invalid, result.Outcome);
    }

    [Fact]
    public async Task A_proposal_snapshots_the_item_changes_nothing_and_approving_it_applies_exactly_the_proposed_fields()
    {
        var item = await CreateItemAsync();
        await _client.TransitionAsync(_opts, item.Id, new RemoteTransitionRequest { TargetStatus = RemoteWorkItemStatus.WorkQueue }, TestActors.Human, TestContext.Current.CancellationToken);
        var runId = Guid.NewGuid();

        var proposal = await ProposeAsync(item.Id, new RemoteCreateEditProposalRequest
        {
            Description = "A sharper description.",
            Tags = new[] { "new-tag" },
            BaseBranchOverride = "",
            Rationale = "The old description no longer matches the code.",
            CreatedByLoopRunId = runId,
        });

        Assert.Equal(RemoteEditProposalStatus.Pending, proposal.Status);
        Assert.Equal(item.Id, proposal.WorkItemId);
        Assert.Null(proposal.Proposed.Title);
        Assert.Equal("A sharper description.", proposal.Proposed.Description);
        Assert.Equal(new[] { "new-tag" }, proposal.Proposed.Tags);
        Assert.Null(proposal.Proposed.BranchNameOverride);
        Assert.Equal("", proposal.Proposed.BaseBranchOverride);
        Assert.Equal("Old backlog item", proposal.Snapshot.Title);
        Assert.Equal("The original description.", proposal.Snapshot.Description);
        Assert.Equal(new[] { "legacy-tag", "HIL" }, proposal.Snapshot.Tags);
        Assert.Equal("feature/original", proposal.Snapshot.BranchNameOverride);
        Assert.Equal("develop", proposal.Snapshot.BaseBranchOverride);
        Assert.Equal("The old description no longer matches the code.", proposal.Rationale);
        Assert.Equal(runId, proposal.CreatedByLoopRunId);
        Assert.Null(proposal.CreatedByChatSessionId);
        Assert.NotEqual(default, proposal.CreatedAt);
        Assert.Null(proposal.DecidedAt);

        var untouched = (await _client.GetAsync(_opts, item.Id, TestContext.Current.CancellationToken))!;
        AssertFieldsEqual(untouched, "Old backlog item", "The original description.",
            new[] { "legacy-tag", "HIL" }, "feature/original", "develop");
        Assert.Equal(1, untouched.PendingEditProposalCount);
        var statusBefore = untouched.Status;

        var approved = await _client.ApproveEditProposalAsync(_opts, item.Id, proposal.Id, TestActors.Human, TestContext.Current.CancellationToken);

        Assert.Equal(EditProposalDecisionOutcome.Applied, approved.Outcome);
        Assert.Equal(RemoteEditProposalStatus.Approved, approved.Proposal!.Status);
        Assert.NotNull(approved.Proposal.DecidedAt);
        AssertFieldsEqual(approved.WorkItem!, "Old backlog item", "A sharper description.",
            new[] { "new-tag" }, "feature/original", null);

        var stored = (await _client.GetAsync(_opts, item.Id, TestContext.Current.CancellationToken))!;
        AssertFieldsEqual(stored, "Old backlog item", "A sharper description.",
            new[] { "new-tag" }, "feature/original", null);
        Assert.Equal(statusBefore, stored.Status);
        Assert.Equal(0, stored.PendingEditProposalCount);
        Assert.Equal(RemoteEditProposalStatus.Approved, (await ReadProposalAsync(item.Id, proposal.Id)).Status);

        // The item's history says why each applied field changed: the proposal's rationale.
        var applied = (await _client.GetHistoryAsync(_opts, item.Id, TestContext.Current.CancellationToken))!
            .TakeWhile(e => e.Field != "status").ToList();
        Assert.Equal(new[] { "baseBranchOverride", "description", "tags" }, applied.Select(e => e.Field).Order(StringComparer.Ordinal));
        Assert.All(applied, e => Assert.Equal("The old description no longer matches the code.", e.Reason));
    }

    [Fact]
    public async Task Approving_after_a_human_edited_a_field_marks_the_proposal_stale_and_keeps_the_human_edit()
    {
        var item = await CreateItemAsync();
        var proposal = await ProposeAsync(item.Id, new RemoteCreateEditProposalRequest { Title = "Agent title" });

        await _client.UpdateAsync(_opts, item.Id, new RemoteUpdateWorkItemRequest { Description = "Edited by a human." }, TestActors.Human, TestContext.Current.CancellationToken);

        var result = await _client.ApproveEditProposalAsync(_opts, item.Id, proposal.Id, TestActors.Human, TestContext.Current.CancellationToken);

        Assert.Equal(EditProposalDecisionOutcome.Stale, result.Outcome);
        Assert.Equal(RemoteEditProposalStatus.Stale, result.Proposal!.Status);
        var stored = (await _client.GetAsync(_opts, item.Id, TestContext.Current.CancellationToken))!;
        AssertFieldsEqual(stored, "Old backlog item", "Edited by a human.",
            new[] { "legacy-tag", "HIL" }, "feature/original", "develop");
        Assert.Equal(RemoteEditProposalStatus.Stale, (await ReadProposalAsync(item.Id, proposal.Id)).Status);
    }

    /// <summary>
    /// Staleness is about the five editable fields only. A status transition
    /// moves the item's UpdatedAt without touching any of them, and must not make a proposal on an active item unapprovable.
    /// </summary>
    [Fact]
    public async Task Changes_outside_the_editable_fields_do_not_make_a_proposal_stale()
    {
        var item = await CreateItemAsync();
        var proposal = await ProposeAsync(item.Id, new RemoteCreateEditProposalRequest { Title = "Agent title" });

        await _client.TransitionAsync(_opts, item.Id, new RemoteTransitionRequest { TargetStatus = RemoteWorkItemStatus.WorkQueue }, TestActors.Human, TestContext.Current.CancellationToken);
        var statusBefore = (await _client.GetAsync(_opts, item.Id, TestContext.Current.CancellationToken))!.Status;
        Assert.NotEqual(RemoteWorkItemStatus.Backlog, statusBefore);

        var result = await _client.ApproveEditProposalAsync(_opts, item.Id, proposal.Id, TestActors.Human, TestContext.Current.CancellationToken);

        Assert.Equal(EditProposalDecisionOutcome.Applied, result.Outcome);
        var stored = (await _client.GetAsync(_opts, item.Id, TestContext.Current.CancellationToken))!;
        Assert.Equal("Agent title", stored.Title);
        Assert.Equal(statusBefore, stored.Status);
    }

    /// <summary>
    /// The check and the write are one step. The human edit here lands after the
    /// approve has started — immediately before its write to the item — which is
    /// the window a read-compare-then-update approve leaves open. An atomic
    /// compare-and-apply sees the item no longer matches the snapshot and
    /// applies nothing.
    /// </summary>
    [Fact]
    public async Task A_human_edit_landing_while_the_approve_is_in_flight_is_never_overwritten()
    {
        var item = await CreateItemAsync();
        var proposal = await ProposeAsync(item.Id, new RemoteCreateEditProposalRequest { Title = "Agent title" });

        _humanEdit.Arm(item.Id, "Edited by a human mid-approve.");
        var result = await _client.ApproveEditProposalAsync(_opts, item.Id, proposal.Id, TestActors.Human, TestContext.Current.CancellationToken);

        Assert.True(_humanEdit.Fired, "the approve never wrote to the work item");
        Assert.Equal(EditProposalDecisionOutcome.Stale, result.Outcome);
        var stored = (await _client.GetAsync(_opts, item.Id, TestContext.Current.CancellationToken))!;
        Assert.Equal("Old backlog item", stored.Title);
        Assert.Equal("Edited by a human mid-approve.", stored.Description);
        Assert.Equal(RemoteEditProposalStatus.Stale, (await ReadProposalAsync(item.Id, proposal.Id)).Status);
    }

    [Fact]
    public async Task Approving_one_of_several_pending_proposals_makes_the_others_stale_and_they_can_no_longer_apply()
    {
        var item = await CreateItemAsync();
        var first = await ProposeAsync(item.Id, new RemoteCreateEditProposalRequest { Title = "First title" });
        var second = await ProposeAsync(item.Id, new RemoteCreateEditProposalRequest { Description = "Second description." });
        var third = await ProposeAsync(item.Id, new RemoteCreateEditProposalRequest { BranchNameOverride = "feature/third" });
        Assert.Equal(3, (await _client.GetAsync(_opts, item.Id, TestContext.Current.CancellationToken))!.PendingEditProposalCount);

        var approved = await _client.ApproveEditProposalAsync(_opts, item.Id, first.Id, TestActors.Human, TestContext.Current.CancellationToken);
        Assert.Equal(EditProposalDecisionOutcome.Applied, approved.Outcome);

        Assert.Equal(RemoteEditProposalStatus.Stale, (await ReadProposalAsync(item.Id, second.Id)).Status);
        Assert.Equal(RemoteEditProposalStatus.Stale, (await ReadProposalAsync(item.Id, third.Id)).Status);
        Assert.Equal(0, (await _client.GetAsync(_opts, item.Id, TestContext.Current.CancellationToken))!.PendingEditProposalCount);

        var late = await _client.ApproveEditProposalAsync(_opts, item.Id, second.Id, TestActors.Human, TestContext.Current.CancellationToken);
        Assert.NotEqual(EditProposalDecisionOutcome.Applied, late.Outcome);
        var stored = (await _client.GetAsync(_opts, item.Id, TestContext.Current.CancellationToken))!;
        AssertFieldsEqual(stored, "First title", "The original description.",
            new[] { "legacy-tag", "HIL" }, "feature/original", "develop");
    }

    [Fact]
    public async Task Rejecting_stores_the_reason_applies_nothing_and_a_decided_proposal_cannot_be_decided_again()
    {
        var item = await CreateItemAsync();
        var proposal = await ProposeAsync(item.Id, new RemoteCreateEditProposalRequest { Title = "Agent title" });

        var rejected = await _client.RejectEditProposalAsync(_opts, item.Id, proposal.Id, "Too vague.", TestActors.Human, TestContext.Current.CancellationToken);

        Assert.Equal(EditProposalDecisionOutcome.Rejected, rejected.Outcome);
        Assert.Equal(RemoteEditProposalStatus.Rejected, rejected.Proposal!.Status);
        Assert.Equal("Too vague.", rejected.Proposal.RejectionReason);
        Assert.NotNull(rejected.Proposal.DecidedAt);
        var listed = await ReadProposalAsync(item.Id, proposal.Id);
        Assert.Equal(RemoteEditProposalStatus.Rejected, listed.Status);
        Assert.Equal("Too vague.", listed.RejectionReason);

        Assert.Equal(EditProposalDecisionOutcome.NotPending, (await _client.ApproveEditProposalAsync(_opts, item.Id, proposal.Id, TestActors.Human, TestContext.Current.CancellationToken)).Outcome);
        Assert.Equal(EditProposalDecisionOutcome.NotPending, (await _client.RejectEditProposalAsync(_opts, item.Id, proposal.Id, "again", TestActors.Human, TestContext.Current.CancellationToken)).Outcome);

        var stored = (await _client.GetAsync(_opts, item.Id, TestContext.Current.CancellationToken))!;
        Assert.Equal("Old backlog item", stored.Title);
        Assert.Equal("Too vague.", (await ReadProposalAsync(item.Id, proposal.Id)).RejectionReason);
    }

    [Fact]
    public async Task An_approved_proposal_cannot_be_approved_or_rejected_again()
    {
        var item = await CreateItemAsync();
        var proposal = await ProposeAsync(item.Id, new RemoteCreateEditProposalRequest { Title = "Agent title" });
        Assert.Equal(EditProposalDecisionOutcome.Applied, (await _client.ApproveEditProposalAsync(_opts, item.Id, proposal.Id, TestActors.Human, TestContext.Current.CancellationToken)).Outcome);
        await _client.UpdateAsync(_opts, item.Id, new RemoteUpdateWorkItemRequest { Title = "Human title" }, TestActors.Human, TestContext.Current.CancellationToken);

        Assert.Equal(EditProposalDecisionOutcome.NotPending, (await _client.ApproveEditProposalAsync(_opts, item.Id, proposal.Id, TestActors.Human, TestContext.Current.CancellationToken)).Outcome);
        Assert.Equal(EditProposalDecisionOutcome.NotPending, (await _client.RejectEditProposalAsync(_opts, item.Id, proposal.Id, null, TestActors.Human, TestContext.Current.CancellationToken)).Outcome);

        Assert.Equal("Human title", (await _client.GetAsync(_opts, item.Id, TestContext.Current.CancellationToken))!.Title);
        Assert.Equal(RemoteEditProposalStatus.Approved, (await ReadProposalAsync(item.Id, proposal.Id)).Status);
    }

    [Fact]
    public async Task An_unknown_proposal_or_one_belonging_to_another_item_is_not_found()
    {
        var item = await CreateItemAsync();
        var other = await CreateItemAsync("Another item");
        var proposal = await ProposeAsync(item.Id, new RemoteCreateEditProposalRequest { Title = "Agent title" });

        Assert.Equal(EditProposalDecisionOutcome.NotFound, (await _client.ApproveEditProposalAsync(_opts, item.Id, Guid.NewGuid(), TestActors.Human, TestContext.Current.CancellationToken)).Outcome);
        Assert.Equal(EditProposalDecisionOutcome.NotFound, (await _client.ApproveEditProposalAsync(_opts, other.Id, proposal.Id, TestActors.Human, TestContext.Current.CancellationToken)).Outcome);
        Assert.Equal(EditProposalDecisionOutcome.NotFound, (await _client.RejectEditProposalAsync(_opts, other.Id, proposal.Id, null, TestActors.Human, TestContext.Current.CancellationToken)).Outcome);

        Assert.Equal("Another item", (await _client.GetAsync(_opts, other.Id, TestContext.Current.CancellationToken))!.Title);
        Assert.Equal(RemoteEditProposalStatus.Pending, (await ReadProposalAsync(item.Id, proposal.Id)).Status);
        Assert.Null(await _client.ListEditProposalsAsync(_opts, "no-such-item", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Creating_a_proposal_is_refused_for_an_unknown_item_and_past_twenty_pending_on_one_item()
    {
        var unknown = await _client.CreateEditProposalAsync(_opts, "no-such-item",
            new RemoteCreateEditProposalRequest { Title = "Agent title" }, TestActors.Human, TestContext.Current.CancellationToken);
        Assert.Equal(EditProposalCreateOutcome.NotFound, unknown.Outcome);

        var item = await CreateItemAsync();
        for (var i = 0; i < 20; i++)
            await ProposeAsync(item.Id, new RemoteCreateEditProposalRequest { Title = $"Title {i}" });

        var overCap = await _client.CreateEditProposalAsync(_opts, item.Id,
            new RemoteCreateEditProposalRequest { Title = "One too many" }, TestActors.Human, TestContext.Current.CancellationToken);

        Assert.Equal(EditProposalCreateOutcome.TooManyPending, overCap.Outcome);
        Assert.Equal(20, (await _client.ListEditProposalsAsync(_opts, item.Id, TestContext.Current.CancellationToken))!.Count);
    }

    [Fact]
    public async Task An_invalid_proposal_is_refused_with_the_servers_reason_and_stores_nothing()
    {
        var item = await CreateItemAsync();

        var blankTitle = await _client.CreateEditProposalAsync(_opts, item.Id,
            new RemoteCreateEditProposalRequest { Title = "   " }, TestActors.Human, TestContext.Current.CancellationToken);
        var nothingProposed = await _client.CreateEditProposalAsync(_opts, item.Id,
            new RemoteCreateEditProposalRequest { Rationale = "no fields" }, TestActors.Human, TestContext.Current.CancellationToken);

        Assert.Equal(EditProposalCreateOutcome.Invalid, blankTitle.Outcome);
        Assert.False(string.IsNullOrWhiteSpace(blankTitle.Error));
        Assert.Equal(EditProposalCreateOutcome.Invalid, nothingProposed.Outcome);
        Assert.Empty((await _client.ListEditProposalsAsync(_opts, item.Id, TestContext.Current.CancellationToken))!);
    }

    [Fact]
    public async Task A_chat_sessions_decided_proposals_are_listed_until_their_decision_is_marked_delivered()
    {
        var chat = Guid.NewGuid();
        var otherChat = Guid.NewGuid();
        var item = await CreateItemAsync();
        var otherItem = await CreateItemAsync("Another item");
        var rejected = await ProposeAsync(item.Id, new RemoteCreateEditProposalRequest { Title = "Rejected title", CreatedByChatSessionId = chat });
        var stillPending = await ProposeAsync(otherItem.Id, new RemoteCreateEditProposalRequest { Title = "Pending title", CreatedByChatSessionId = chat });
        var otherChats = await ProposeAsync(item.Id, new RemoteCreateEditProposalRequest { Title = "Other chat title", CreatedByChatSessionId = otherChat });
        await _client.RejectEditProposalAsync(_opts, item.Id, rejected.Id, "Too vague.", TestActors.Human, TestContext.Current.CancellationToken);
        await _client.RejectEditProposalAsync(_opts, item.Id, otherChats.Id, null, TestActors.Human, TestContext.Current.CancellationToken);

        var undelivered = new RemoteEditProposalQuery { CreatedByChatSessionId = chat, UndeliveredOnly = true };
        var due = await _client.QueryEditProposalsAsync(_opts, undelivered, TestContext.Current.CancellationToken);
        Assert.Equal(rejected.Id, Assert.Single(due).Id);
        Assert.Equal("Too vague.", due[0].RejectionReason);

        // A pending proposal has no decision to deliver, so acknowledging it early
        // must not swallow the decision it gets later.
        await _client.MarkEditProposalDecisionsDeliveredAsync(_opts, new[] { rejected.Id, stillPending.Id }, TestActors.Human, TestContext.Current.CancellationToken);
        Assert.Empty(await _client.QueryEditProposalsAsync(_opts, undelivered, TestContext.Current.CancellationToken));

        await _client.RejectEditProposalAsync(_opts, otherItem.Id, stillPending.Id, "No.", TestActors.Human, TestContext.Current.CancellationToken);
        Assert.Equal(stillPending.Id, Assert.Single(await _client.QueryEditProposalsAsync(_opts, undelivered, TestContext.Current.CancellationToken)).Id);

        var pending = await _client.QueryEditProposalsAsync(_opts, new RemoteEditProposalQuery { Status = RemoteEditProposalStatus.Pending }, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(pending, p => p.WorkItemId == item.Id || p.WorkItemId == otherItem.Id);
        var chatsAll = await _client.QueryEditProposalsAsync(_opts, new RemoteEditProposalQuery { CreatedByChatSessionId = chat }, TestContext.Current.CancellationToken);
        Assert.Equal(new[] { rejected.Id, stillPending.Id }.OrderBy(x => x), chatsAll.Select(p => p.Id).OrderBy(x => x));
    }

    [Fact]
    public async Task Pending_proposals_are_listed_across_items()
    {
        var item = await CreateItemAsync();
        var otherItem = await CreateItemAsync("Another item");
        var a = await ProposeAsync(item.Id, new RemoteCreateEditProposalRequest { Title = "A" });
        var b = await ProposeAsync(otherItem.Id, new RemoteCreateEditProposalRequest { Title = "B" });
        var decided = await ProposeAsync(otherItem.Id, new RemoteCreateEditProposalRequest { Title = "C" });
        await _client.RejectEditProposalAsync(_opts, otherItem.Id, decided.Id, null, TestActors.Human, TestContext.Current.CancellationToken);

        var pending = await _client.QueryEditProposalsAsync(_opts, new RemoteEditProposalQuery { Status = RemoteEditProposalStatus.Pending }, TestContext.Current.CancellationToken);

        Assert.Equal(new[] { a.Id, b.Id }.OrderBy(x => x), pending.Where(p => p.WorkItemId == item.Id || p.WorkItemId == otherItem.Id).Select(p => p.Id).OrderBy(x => x));
        Assert.Equal(1, Assert.Single(await _client.ListAsync(_opts, null, null, TestContext.Current.CancellationToken), w => w.Id == item.Id).PendingEditProposalCount);
    }

    [Fact]
    public async Task Proposals_are_listed_by_the_loop_runs_that_made_them()
    {
        var item = await CreateItemAsync();
        var otherItem = await CreateItemAsync("Another item");
        var run = Guid.NewGuid();
        var secondRun = Guid.NewGuid();
        var byRun = await ProposeAsync(item.Id, new RemoteCreateEditProposalRequest { Title = "A", CreatedByLoopRunId = run });
        var bySecondRun = await ProposeAsync(otherItem.Id, new RemoteCreateEditProposalRequest { Title = "B", CreatedByLoopRunId = secondRun });
        var decided = await ProposeAsync(otherItem.Id, new RemoteCreateEditProposalRequest { Title = "C", CreatedByLoopRunId = run });
        await _client.RejectEditProposalAsync(_opts, otherItem.Id, decided.Id, null, TestActors.Human, TestContext.Current.CancellationToken);
        await ProposeAsync(item.Id, new RemoteCreateEditProposalRequest { Title = "D", CreatedByLoopRunId = Guid.NewGuid() });
        await ProposeAsync(item.Id, new RemoteCreateEditProposalRequest { Title = "E", CreatedByChatSessionId = Guid.NewGuid() });

        var both = await _client.QueryEditProposalsAsync(_opts,
            new RemoteEditProposalQuery { CreatedByLoopRunIds = new[] { run, secondRun } }, TestContext.Current.CancellationToken);
        var onePending = await _client.QueryEditProposalsAsync(_opts,
            new RemoteEditProposalQuery { CreatedByLoopRunIds = new[] { run }, Status = RemoteEditProposalStatus.Pending }, TestContext.Current.CancellationToken);

        Assert.Equal(new[] { byRun.Id, bySecondRun.Id, decided.Id }.OrderBy(x => x), both.Select(p => p.Id).OrderBy(x => x));
        Assert.Equal(byRun.Id, Assert.Single(onePending).Id);
    }

    [Fact]
    public async Task Anchors_are_stored_as_given_and_survive_approve_reject_and_stale()
    {
        var item = await CreateItemAsync();
        var run = Guid.NewGuid();
        var step = Guid.NewGuid();
        var chat = Guid.NewGuid();
        var fromLoop = await ProposeAsync(item.Id, new RemoteCreateEditProposalRequest
        {
            Title = "Loop title", CreatedByLoopRunId = run, CreatedByRunNodeId = step,
        });
        var fromChat = await ProposeAsync(item.Id, new RemoteCreateEditProposalRequest
        {
            Description = "Chat description.", CreatedByChatSessionId = chat, ChatReplySequence = 0,
        });
        var rejected = await ProposeAsync(item.Id, new RemoteCreateEditProposalRequest
        {
            Tags = new[] { "chat-tag" }, CreatedByChatSessionId = chat, ChatReplySequence = 7,
        });
        var unanchored = await ProposeAsync(item.Id, new RemoteCreateEditProposalRequest
        {
            BranchNameOverride = "feature/unanchored", CreatedByLoopRunId = run,
        });
        Assert.Equal((step, (int?)null), (fromLoop.CreatedByRunNodeId, fromLoop.ChatReplySequence));
        Assert.Equal(((Guid?)null, (int?)0), (fromChat.CreatedByRunNodeId, fromChat.ChatReplySequence));

        var reject = await _client.RejectEditProposalAsync(_opts, item.Id, rejected.Id, "No.", TestActors.Human, TestContext.Current.CancellationToken);
        var approve = await _client.ApproveEditProposalAsync(_opts, item.Id, fromLoop.Id, TestActors.Human, TestContext.Current.CancellationToken);

        Assert.Equal(((Guid?)null, (int?)7), (reject.Proposal!.CreatedByRunNodeId, reject.Proposal.ChatReplySequence));
        Assert.Equal((step, (int?)null), (approve.Proposal!.CreatedByRunNodeId, approve.Proposal.ChatReplySequence));
        var listed = (await _client.ListEditProposalsAsync(_opts, item.Id, TestContext.Current.CancellationToken))!
            .ToDictionary(p => p.Id, p => (p.Status, p.CreatedByRunNodeId, p.ChatReplySequence));
        Assert.Equal(new Dictionary<Guid, (RemoteEditProposalStatus, Guid?, int?)>
        {
            [fromLoop.Id] = (RemoteEditProposalStatus.Approved, step, null),
            [fromChat.Id] = (RemoteEditProposalStatus.Stale, null, 0),
            [rejected.Id] = (RemoteEditProposalStatus.Rejected, null, 7),
            [unanchored.Id] = (RemoteEditProposalStatus.Stale, null, null),
        }, listed);
        var chats = await _client.QueryEditProposalsAsync(_opts,
            new RemoteEditProposalQuery { CreatedByChatSessionId = chat }, TestContext.Current.CancellationToken);
        Assert.Equal(new Dictionary<Guid, int?> { [fromChat.Id] = 0, [rejected.Id] = 7 },
            chats.ToDictionary(p => p.Id, p => p.ChatReplySequence));
    }

    public enum BadAnchor { StepWithoutRun, StepOnAChatProposal, ReplyWithoutChat, ReplyOnALoopProposal, NegativeReply }

    [Theory]
    [InlineData(BadAnchor.StepWithoutRun)]
    [InlineData(BadAnchor.StepOnAChatProposal)]
    [InlineData(BadAnchor.ReplyWithoutChat)]
    [InlineData(BadAnchor.ReplyOnALoopProposal)]
    [InlineData(BadAnchor.NegativeReply)]
    public async Task An_anchor_that_does_not_match_its_origin_is_refused_and_stores_nothing(BadAnchor bad)
    {
        var item = await CreateItemAsync();
        var request = new RemoteCreateEditProposalRequest { Title = "Agent title" };
        switch (bad)
        {
            case BadAnchor.StepWithoutRun:
                request.CreatedByRunNodeId = Guid.NewGuid();
                break;
            case BadAnchor.StepOnAChatProposal:
                request.CreatedByChatSessionId = Guid.NewGuid();
                request.CreatedByRunNodeId = Guid.NewGuid();
                break;
            case BadAnchor.ReplyWithoutChat:
                request.ChatReplySequence = 3;
                break;
            case BadAnchor.ReplyOnALoopProposal:
                request.CreatedByLoopRunId = Guid.NewGuid();
                request.ChatReplySequence = 3;
                break;
            case BadAnchor.NegativeReply:
                request.CreatedByChatSessionId = Guid.NewGuid();
                request.ChatReplySequence = -1;
                break;
        }

        var result = await _client.CreateEditProposalAsync(_opts, item.Id, request, TestActors.Human, TestContext.Current.CancellationToken);

        Assert.Equal(EditProposalCreateOutcome.Invalid, result.Outcome);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
        Assert.Empty((await _client.ListEditProposalsAsync(_opts, item.Id, TestContext.Current.CancellationToken))!);
    }

    [Fact]
    public async Task A_dependency_proposal_snapshots_the_set_names_its_items_and_approving_applies_the_snapshot_minus_removals_plus_additions()
    {
        var item = await CreateItemAsync();
        var kept = await CreateItemAsync("Kept dependency");
        var dropped = await CreateItemAsync("Dropped dependency");
        var added = await CreateItemAsync("Chat tab");
        var gone = await CreateItemAsync("Soon deleted");
        Assert.True(await _client.AddDependencyAsync(_opts, item.Id, kept.Id, TestActors.Human, TestContext.Current.CancellationToken));
        Assert.True(await _client.AddDependencyAsync(_opts, item.Id, dropped.Id, TestActors.Human, TestContext.Current.CancellationToken));

        var proposal = await ProposeAsync(item.Id, new RemoteCreateEditProposalRequest
        {
            Description = "A sharper description.",
            AddDependencies = new[] { added.Id },
            RemoveDependencies = new[] { dropped.Id },
        });
        var other = await ProposeAsync(item.Id, new RemoteCreateEditProposalRequest { AddDependencies = new[] { gone.Id } });
        Assert.True(await _client.DeleteAsync(_opts, gone.Id, TestActors.Human, TestContext.Current.CancellationToken));

        Assert.Equal(new[] { kept.Id, dropped.Id }.Order(), proposal.Snapshot.Dependencies!.Order());
        Assert.Equal(new[] { (added.Id, (string?)"Chat tab") }, proposal.Proposed.AddDependencies!.Select(d => (d.Id, d.Title)));
        Assert.Equal(new[] { (dropped.Id, (string?)"Dropped dependency") }, proposal.Proposed.RemoveDependencies!.Select(d => (d.Id, d.Title)));
        var otherRead = await ReadProposalAsync(item.Id, other.Id);
        Assert.Equal(new[] { (gone.Id, (string?)null) }, otherRead.Proposed.AddDependencies!.Select(d => (d.Id, d.Title)));
        Assert.Equal(new[] { kept.Id, dropped.Id }.Order(), (await _client.GetAsync(_opts, item.Id, TestContext.Current.CancellationToken))!.Dependencies.Order());

        var approved = await _client.ApproveEditProposalAsync(_opts, item.Id, proposal.Id, TestActors.Human, TestContext.Current.CancellationToken);

        Assert.Equal(EditProposalDecisionOutcome.Applied, approved.Outcome);
        Assert.Equal(new[] { (added.Id, (string?)"Chat tab") }, approved.Proposal!.Proposed.AddDependencies!.Select(d => (d.Id, d.Title)));
        var stored = (await _client.GetAsync(_opts, item.Id, TestContext.Current.CancellationToken))!;
        Assert.Equal(new[] { kept.Id, added.Id }.Order(), stored.Dependencies.Order());
        Assert.Equal("A sharper description.", stored.Description);
        Assert.Equal(RemoteEditProposalStatus.Stale, (await ReadProposalAsync(item.Id, other.Id)).Status);
    }

    /// <summary>
    /// The dependency set is compared in the same step as the write: an edge a
    /// human adds after the approve started is never dropped by applying the
    /// proposal against the set it was made from.
    /// </summary>
    [Fact]
    public async Task A_dependency_change_landing_while_the_approve_is_in_flight_is_never_overwritten()
    {
        var item = await CreateItemAsync();
        var dropped = await CreateItemAsync("Dropped dependency");
        var humanAdded = await CreateItemAsync("Added by a human");
        Assert.True(await _client.AddDependencyAsync(_opts, item.Id, dropped.Id, TestActors.Human, TestContext.Current.CancellationToken));
        var proposal = await ProposeAsync(item.Id, new RemoteCreateEditProposalRequest { RemoveDependencies = new[] { dropped.Id } });

        _humanEdit.ArmDependencies(item.Id, new[] { dropped.Id, humanAdded.Id });
        var result = await _client.ApproveEditProposalAsync(_opts, item.Id, proposal.Id, TestActors.Human, TestContext.Current.CancellationToken);

        Assert.True(_humanEdit.Fired, "the approve never wrote to the work item");
        Assert.Equal(EditProposalDecisionOutcome.Stale, result.Outcome);
        Assert.Equal(new[] { dropped.Id, humanAdded.Id }.Order(),
            (await _client.GetAsync(_opts, item.Id, TestContext.Current.CancellationToken))!.Dependencies.Order());
        Assert.Equal(RemoteEditProposalStatus.Stale, (await ReadProposalAsync(item.Id, proposal.Id)).Status);
    }

    [Fact]
    public async Task Deleting_a_work_item_removes_its_proposals()
    {
        var item = await CreateItemAsync();
        var keep = await CreateItemAsync("Another item");
        await ProposeAsync(item.Id, new RemoteCreateEditProposalRequest { Title = "Gone with the item" });
        var kept = await ProposeAsync(keep.Id, new RemoteCreateEditProposalRequest { Title = "Stays" });

        Assert.True(await _client.DeleteAsync(_opts, item.Id, TestActors.Human, TestContext.Current.CancellationToken));

        var remaining = await _client.QueryEditProposalsAsync(_opts, new RemoteEditProposalQuery(), TestContext.Current.CancellationToken);
        Assert.Equal(kept.Id, Assert.Single(remaining, p => p.WorkItemId == item.Id || p.WorkItemId == keep.Id).Id);
    }

    /// <summary>
    /// Plays a human's edit to one work item immediately before the next EF
    /// command that writes the WorkItems table — on the approving command's own
    /// connection and transaction, so it is exactly as if the human's save
    /// committed in the gap between an approve starting and it writing.
    /// </summary>
    public sealed class HumanEditBeforeWorkItemWrite : DbCommandInterceptor
    {
        private string? _workItemId;
        private string _column = "Description";
        private string? _value;

        public bool Fired { get; private set; }

        public void Reset()
        {
            _workItemId = null;
            Fired = false;
        }

        public void Arm(string workItemId, string description) => Arm(workItemId, "Description", description);

        public void ArmDependencies(string workItemId, IReadOnlyList<string> dependencies)
            => Arm(workItemId, "DependenciesJson", System.Text.Json.JsonSerializer.Serialize(dependencies));

        private void Arm(string workItemId, string column, string value)
        {
            Fired = false;
            _workItemId = workItemId;
            _column = column;
            _value = value;
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            MaybeEdit(command);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            MaybeEdit(command);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            MaybeEdit(command);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            MaybeEdit(command);
            return ValueTask.FromResult(result);
        }

        private void MaybeEdit(DbCommand command)
        {
            if (_workItemId is null || !command.CommandText.Contains("UPDATE \"WorkItems\"", StringComparison.Ordinal))
                return;
            var workItemId = _workItemId;
            _workItemId = null;

            using var edit = command.Connection!.CreateCommand();
            edit.Transaction = command.Transaction;
            edit.CommandText = $"UPDATE \"WorkItems\" SET \"{_column}\" = $value WHERE \"Id\" = $id";
            var value = edit.CreateParameter();
            value.ParameterName = "$value";
            value.Value = _value;
            edit.Parameters.Add(value);
            var id = edit.CreateParameter();
            id.ParameterName = "$id";
            id.Value = workItemId;
            edit.Parameters.Add(id);
            Assert.Equal(1, edit.ExecuteNonQuery());
            Fired = true;
        }
    }
}
