using ILD.Data;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using ILD.Tests.Fakes;
using Moq;

namespace ILD.Tests;

public class PRNodeExecutorTests
{
    private const string ExistingPrUrl = "https://example.com/o/r/pull/7";

    private static void ExpectCreatedPr(Mock<IRemoteProvider> remote, string prUrl = "https://example.com/o/r/pull/42")
        => remote.Setup(r => r.CreatePullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(new RemotePrResult(null, prUrl, RemotePrStatus.Open, null));

    [Fact]
    public async Task When_PR_exists_and_nothing_is_queued_posts_nothing_and_parks()
    {
        // Strict mock — verifies the remote was never invoked at all.
        var b = new PrNodeBuilder(strictRemote: true);
        b.Run.PrUrl = ExistingPrUrl;

        var outcomes = await b.RunAsync();

        Assert.Contains(outcomes, o => o is NodeOutcome.WaitingAction);
        Assert.DoesNotContain(outcomes, o => o is NodeOutcome.Fail);
    }

    [Fact]
    public async Task When_prompt_template_set_renders_it_to_announce_and_park()
    {
        // Strict — the existing PR with no comment template means the remote is never touched.
        var b = new PrNodeBuilder(strictRemote: true);
        b.WorkItem.Title = "Title";
        b.Run.PrUrl = ExistingPrUrl;
        b.Node.Config = """{"prompt":"Please merge {{WorkItem.Title}}"}""";
        var rendering = new Mock<IPromptRenderingService>();
        rendering.Setup(r => r.RenderAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<WorkItemView>(), It.IsAny<string?>()))
            .ReturnsAsync((string template, Guid _, WorkItemView _, string? _) => template.Replace("{{WorkItem.Title}}", "Title"));
        b.Rendering = rendering.Object;

        var outcomes = await b.RunAsync();

        // The rendered template — not the raw template or the PR URL — is both
        // announced as the node input and surfaced as the parked node's content.
        var starting = outcomes.OfType<NodeOutcome.NodeStarting>().Single();
        Assert.Equal("Please merge Title", starting.EffectiveInput);
        var waiting = outcomes.OfType<NodeOutcome.WaitingAction>().Single();
        Assert.Equal(HumanFeedbackReasons.PrAwaitingMerge, waiting.Reason);
        Assert.Equal("Please merge Title", waiting.Output);
    }

    /// <summary>
    /// A PR template written around global variables must not go out without
    /// them: when rendering cannot read them the node fails, and nothing is
    /// opened. A template without globals keeps the fallback it always had.
    /// </summary>
    [Theory]
    [InlineData("""{"prompt":"Review with {{Global.rules}}"}""", true, true)]
    [InlineData("""{"prompt":"Open it","prDescriptionTemplate":"Written per {{Global.rules}}"}""", false, true)]
    [InlineData("""{"prompt":"Please merge {{WorkItem.Title}}"}""", true, false)]
    [InlineData("""{"prompt":"Open it","prDescriptionTemplate":"About {{WorkItem.Title}}"}""", false, false)]
    public async Task A_render_failure_fails_the_node_only_for_a_template_that_uses_globals(string config, bool hasPr, bool fails)
    {
        var b = new PrNodeBuilder();
        ExpectCreatedPr(b.Remote);
        var rendering = new Mock<IPromptRenderingService>();
        rendering.Setup(r => r.RenderAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<WorkItemView>(), It.IsAny<string?>()))
            .ThrowsAsync(new InvalidOperationException("database unreachable"));
        b.Rendering = rendering.Object;
        b.Node.Config = config;
        b.Run.PrUrl = hasPr ? ExistingPrUrl : null;

        var outcomes = await b.RunAsync();

        if (fails)
        {
            var fail = Assert.IsType<NodeOutcome.Fail>(outcomes.Last());
            Assert.Equal(EdgeType.OnFailure, fail.Edge);
            Assert.Contains("database unreachable", fail.Reason);
            b.Remote.Verify(r => r.CreatePullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }
        else
        {
            Assert.DoesNotContain(outcomes, o => o is NodeOutcome.Fail);
        }
    }

    [Fact]
    public async Task When_no_prompt_template_parks_with_pr_url()
    {
        var b = new PrNodeBuilder(strictRemote: true);
        b.Run.PrUrl = ExistingPrUrl;

        var outcomes = await b.RunAsync();

        // No prompt template to render — the PR URL is kept as the parked content.
        var waiting = outcomes.OfType<NodeOutcome.WaitingAction>().Single();
        Assert.Equal(ExistingPrUrl, waiting.Output);
    }

    [Fact]
    public async Task PR_targets_the_base_branch_the_run_was_built_from_not_the_repository_default()
    {
        // "Continue on a branch" and "hotfix a branch" only make sense if the
        // work goes back to that branch. The Start node rebased the worktree
        // onto it; opening the PR against main would ask for a diff nobody
        // wanted.
        var b = new PrNodeBuilder();
        b.Run.BaseBranchOverride = "release/1.0";
        b.Remote.Setup(r => r.CreatePullRequestAsync(b.Repository.CloneUrl, It.IsAny<string>(), "release/1.0", "T", It.IsAny<string>()))
            .ReturnsAsync(new RemotePrResult(null, "https://example.com/o/r/pull/42", RemotePrStatus.Open, null));

        var outcomes = await b.RunAsync();

        Assert.DoesNotContain(outcomes, o => o is NodeOutcome.Fail);
        Assert.Contains(outcomes, o => o is NodeOutcome.PrCreated);
        b.Remote.Verify(r => r.CreatePullRequestAsync(
            b.Repository.CloneUrl, It.IsAny<string>(), "release/1.0", "T", It.IsAny<string>()), Times.Once);
        b.Remote.Verify(r => r.CreatePullRequestAsync(
            It.IsAny<string>(), It.IsAny<string>(), "main", It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task A_run_continuing_a_branch_reuses_the_pull_request_already_open_for_it()
    {
        var b = new PrNodeBuilder();
        b.Run.UseExistingBranch = true;
        b.Run.BranchName = "Planning";
        b.Remote.Setup(r => r.FindOpenPullRequestAsync(b.Repository.CloneUrl, "Planning"))
            .ReturnsAsync(new RemotePrResult(null, "https://example.com/o/r/pull/7", RemotePrStatus.Open, null));

        var outcomes = await b.RunAsync();

        Assert.DoesNotContain(outcomes, o => o is NodeOutcome.Fail);
        Assert.Equal("https://example.com/o/r/pull/7", outcomes.OfType<NodeOutcome.PrCreated>().Single().PrUrl);
        b.Remote.Verify(r => r.CreatePullRequestAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task A_run_continuing_a_branch_fails_clearly_when_the_open_pull_request_targets_another_base()
    {
        var b = new PrNodeBuilder();
        b.Run.UseExistingBranch = true;
        b.Run.BranchName = "Planning";
        b.Run.BaseBranchOverride = "release/2.0";
        b.Remote.Setup(r => r.FindOpenPullRequestAsync(b.Repository.CloneUrl, "Planning"))
            .ReturnsAsync(new RemotePrResult(null, "https://example.com/o/r/pull/7", RemotePrStatus.Open, null, "release/1.0"));

        var outcomes = await b.RunAsync();

        var fail = outcomes.OfType<NodeOutcome.Fail>().Single();
        Assert.Contains("targets 'release/1.0'", fail.Reason);
        Assert.Contains("base branch is 'release/2.0'", fail.Reason);
        Assert.DoesNotContain(outcomes, o => o is NodeOutcome.PrCreated);
    }

    [Fact]
    public async Task A_run_continuing_a_branch_opens_a_pull_request_when_none_is_open()
    {
        var b = new PrNodeBuilder();
        b.Run.UseExistingBranch = true;
        b.Run.BranchName = "Planning";
        b.Remote.Setup(r => r.FindOpenPullRequestAsync(It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync((RemotePrResult?)null);
        ExpectCreatedPr(b.Remote);

        var outcomes = await b.RunAsync();

        Assert.Contains(outcomes, o => o is NodeOutcome.PrCreated);
        b.Remote.Verify(r => r.CreatePullRequestAsync(
            b.Repository.CloneUrl, "Planning", "main", "T", It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task A_run_on_a_generated_branch_never_looks_for_an_existing_pull_request()
    {
        var b = new PrNodeBuilder();
        ExpectCreatedPr(b.Remote);

        await b.RunAsync();

        b.Remote.Verify(r => r.FindOpenPullRequestAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task PR_is_opened_on_the_runs_repository_after_the_item_was_repointed()
    {
        // An edit to the item's repository is never retroactive: this run's
        // branch lives in the repository the run was created on.
        var b = new PrNodeBuilder(cloneUrl: "https://example.com/o/a.git");
        var runRepo = b.Repository;
        var editedRepo = new Repository { Id = Guid.NewGuid(), Name = "b", CloneUrl = "https://example.com/o/b.git", DefaultBranch = "main", RemoteProviderId = Guid.NewGuid() };
        b.Providers.Setup(s => s.GetRepositoryByIdAsync(editedRepo.Id)).ReturnsAsync(editedRepo);
        b.WorkItem.RepositoryId = editedRepo.Id;
        b.WorkItem.RunRepositoryId = runRepo.Id;
        b.Run.RepositoryId = runRepo.Id;
        ExpectCreatedPr(b.Remote, "https://example.com/o/a/pull/42");

        await b.RunAsync();

        b.Remote.Verify(r => r.CreatePullRequestAsync(
            runRepo.CloneUrl, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Once);
        b.Remote.Verify(r => r.CreatePullRequestAsync(
            editedRepo.CloneUrl, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task The_commits_ahead_guard_measures_against_the_run_base_branch()
    {
        // The guard exists to stop an empty PR. Measured against origin/main it
        // would count every commit on release/1.0 as "ahead" and wave through a
        // branch that has nothing of its own.
        var worktree = Path.Combine(Path.GetTempPath(), "ild-pr-base-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(worktree);
        try
        {
            var b = new PrNodeBuilder();
            b.RepositoryManager.Setup(m => m.HasUncommittedChangesAsync(worktree)).ReturnsAsync(false);
            b.RepositoryManager.Setup(m => m.PushAsync(worktree, It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<GitAuthOptions?>()))
                .ReturnsAsync((true, (string?)null));
            b.RepositoryManager.Setup(m => m.GetCommitsAheadCountAsync(worktree, "origin/release/1.0")).ReturnsAsync(0);
            // Against the repository default the branch would look non-empty.
            b.RepositoryManager.Setup(m => m.GetCommitsAheadCountAsync(worktree, "origin/main")).ReturnsAsync(9);
            b.Run.WorktreePath = worktree;
            b.Run.BaseBranchOverride = "release/1.0";

            var outcomes = await b.RunAsync();

            var fail = outcomes.OfType<NodeOutcome.Fail>().Single();
            Assert.Contains("origin/release/1.0", fail.Reason);
            Assert.DoesNotContain(outcomes, o => o is NodeOutcome.PrCreated);
        }
        finally
        {
            try { Directory.Delete(worktree, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task When_creating_PR_and_Merge_is_Allow_enables_auto_merge()
    {
        var b = new PrNodeBuilder();
        b.WorkItem.Permissions = new RemoteWorkItemPermissions { OpenPr = RemoteWorkItemPermissionState.Allow, Merge = RemoteWorkItemPermissionState.Allow };
        b.Remote.Setup(r => r.CreatePullRequestAsync(b.Repository.CloneUrl, It.IsAny<string>(), "main", "T", It.IsAny<string>()))
            .ReturnsAsync(new RemotePrResult(null, "https://example.com/o/r/pull/42", RemotePrStatus.Open, null));
        b.Remote.Setup(r => r.EnablePullRequestAutoMergeAsync(b.Repository.CloneUrl, "42")).ReturnsAsync(true);

        // No worktree path → the commit/push prep is skipped and the node goes
        // straight to PR creation, where auto-merge is turned on.
        var outcomes = await b.RunAsync();

        Assert.Contains(outcomes, o => o is NodeOutcome.PrCreated);
        Assert.DoesNotContain(outcomes, o => o is NodeOutcome.Fail);
        b.Remote.Verify(r => r.EnablePullRequestAutoMergeAsync(b.Repository.CloneUrl, "42"), Times.Once);
    }

    [Fact]
    public async Task When_creating_PR_and_Merge_is_Ask_does_not_enable_auto_merge()
    {
        var b = new PrNodeBuilder();
        ExpectCreatedPr(b.Remote);

        var outcomes = await b.RunAsync();

        Assert.Contains(outcomes, o => o is NodeOutcome.PrCreated);
        b.Remote.Verify(r => r.EnablePullRequestAutoMergeAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_AutoMerge_tag_alone_does_not_enable_auto_merge(bool permissionsUnwritten)
    {
        var b = new PrNodeBuilder();
        b.WorkItem.Tags = new[] { "AutoMerge" };
        b.WorkItem.Permissions = permissionsUnwritten ? null : new RemoteWorkItemPermissions { OpenPr = RemoteWorkItemPermissionState.Allow, Merge = RemoteWorkItemPermissionState.Ask };
        ExpectCreatedPr(b.Remote, "https://example.com/o/r/pull/7");

        await b.RunAsync();

        b.Remote.Verify(r => r.EnablePullRequestAutoMergeAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    /// <summary>
    /// The PR node for an item with a store to record on, and the
    /// provider's answer to turning native auto-merge on.
    /// </summary>
    private static (PrNodeBuilder Node, Mock<ILoopRunStore> Runs) AutoMergeNode(
        RemoteWorkItemPermissionState merge, Action<Mock<IRemoteProvider>> nativeAutoMerge)
    {
        var b = new PrNodeBuilder();
        b.WorkItem.Permissions = new RemoteWorkItemPermissions { OpenPr = RemoteWorkItemPermissionState.Allow, Merge = merge };
        ExpectCreatedPr(b.Remote);
        nativeAutoMerge(b.Remote);
        var runs = new Mock<ILoopRunStore>();
        runs.Setup(s => s.TrySetPrAutoMergeAsync(It.IsAny<Guid>(), It.IsAny<PrAutoMerge?>(), It.IsAny<PrAutoMerge>(), It.IsAny<string?>()))
            .ReturnsAsync(true);
        b.Runs = runs.Object;
        return (b, runs);
    }

    [Theory]
    [InlineData("enabled", PrAutoMerge.Native)]
    [InlineData("unsupported", PrAutoMerge.IldPending)]
    [InlineData("throws", PrAutoMerge.IldPendingUnconfirmed)]
    public async Task A_PR_with_Merge_Allow_records_whether_the_provider_or_ILD_will_merge_it(string native, PrAutoMerge expected)
    {
        var (b, runs) = AutoMergeNode(RemoteWorkItemPermissionState.Allow, r =>
        {
            var call = r.Setup(x => x.EnablePullRequestAutoMergeAsync("https://example.com/o/r.git", "42"));
            if (native == "throws")
                call.ThrowsAsync(new TaskCanceledException("no answer"));
            else
                call.ReturnsAsync(native == "enabled");
        });

        var outcomes = await b.RunAsync();

        // Native is still tried first, and a refusal of any kind never fails the node.
        b.Remote.Verify(r => r.EnablePullRequestAutoMergeAsync("https://example.com/o/r.git", "42"), Times.Once);
        Assert.DoesNotContain(outcomes, o => o is NodeOutcome.Fail);
        Assert.Contains(outcomes, o => o is NodeOutcome.PrCreated);
        Assert.Equal(HumanFeedbackReasons.PrAwaitingMerge, outcomes.OfType<NodeOutcome.WaitingAction>().Single().Reason);
        runs.Verify(s => s.TrySetPrAutoMergeAsync(b.Run.Id, null, expected, It.IsAny<string?>()), Times.Once);
        runs.Verify(s => s.TrySetPrAutoMergeAsync(It.IsAny<Guid>(), It.IsAny<PrAutoMerge?>(), It.IsAny<PrAutoMerge>(), It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task A_PR_whose_Merge_was_switched_to_Ask_during_the_push_does_not_arm_auto_merge()
    {
        var (b, runs) = AutoMergeNode(RemoteWorkItemPermissionState.Allow, r =>
            r.Setup(x => x.EnablePullRequestAutoMergeAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true));
        b.WorkItems.Setup(m => m.IsMergeAllowedAsync(It.IsAny<string>())).ReturnsAsync(false);

        var outcomes = await b.RunAsync();

        Assert.Contains(outcomes, o => o is NodeOutcome.PrCreated);
        b.Remote.Verify(r => r.EnablePullRequestAutoMergeAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        runs.Verify(s => s.TrySetPrAutoMergeAsync(It.IsAny<Guid>(), It.IsAny<PrAutoMerge?>(), It.IsAny<PrAutoMerge>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task A_visit_to_an_open_PR_whose_Merge_was_switched_to_Ask_meanwhile_does_not_arm_auto_merge()
    {
        var (b, runs) = AutoMergeNode(RemoteWorkItemPermissionState.Allow, r =>
            r.Setup(x => x.GetPullRequestStatusAsync(It.IsAny<string>(), "42")).ReturnsAsync(RemotePrStatus.Open));
        b.Run.PrUrl = "https://example.com/o/r/pull/42";
        b.WorkItems.Setup(m => m.IsMergeAllowedAsync(It.IsAny<string>())).ReturnsAsync(false);

        await b.RunAsync();

        b.Remote.Verify(r => r.EnablePullRequestAutoMergeAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        runs.Verify(s => s.TrySetPrAutoMergeAsync(It.IsAny<Guid>(), It.IsAny<PrAutoMerge?>(), It.IsAny<PrAutoMerge>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task A_PR_whose_Merge_was_switched_to_Ask_while_it_was_being_armed_is_disarmed()
    {
        var (b, runs) = AutoMergeNode(RemoteWorkItemPermissionState.Allow, r =>
        {
            r.Setup(x => x.EnablePullRequestAutoMergeAsync(It.IsAny<string>(), "42")).ReturnsAsync(true);
            r.Setup(x => x.DisablePullRequestAutoMergeAsync(It.IsAny<string>(), "42")).ReturnsAsync(true);
        });
        b.WorkItems.SetupSequence(m => m.IsMergeAllowedAsync(It.IsAny<string>())).ReturnsAsync(true).ReturnsAsync(false).ReturnsAsync(false);

        var outcomes = await b.RunAsync();

        Assert.Equal(HumanFeedbackReasons.PrAwaitingMerge, outcomes.OfType<NodeOutcome.WaitingAction>().Single().Reason);
        b.Remote.Verify(r => r.DisablePullRequestAutoMergeAsync(It.IsAny<string>(), "42"), Times.Once);
        runs.Verify(s => s.TrySetPrAutoMergeAsync(b.Run.Id, null, PrAutoMerge.Native, It.IsAny<string?>()), Times.Once);
        runs.Verify(s => s.TrySetPrAutoMergeAsync(b.Run.Id, PrAutoMerge.Native, PrAutoMerge.Disarming, It.IsAny<string?>()), Times.Once);
        runs.Verify(s => s.TrySetPrAutoMergeAsync(b.Run.Id, PrAutoMerge.Disarming, PrAutoMerge.Disarmed, It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task A_PR_whose_Merge_permission_cannot_be_read_again_still_parks_on_the_merge_wait_without_arming()
    {
        var (b, runs) = AutoMergeNode(RemoteWorkItemPermissionState.Allow, r =>
            r.Setup(x => x.EnablePullRequestAutoMergeAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true));
        b.WorkItems.Setup(m => m.IsMergeAllowedAsync(It.IsAny<string>())).ThrowsAsync(new HttpRequestException("down"));

        var outcomes = await b.RunAsync();

        Assert.Contains(outcomes, o => o is NodeOutcome.PrCreated);
        Assert.Equal(HumanFeedbackReasons.PrAwaitingMerge, outcomes.OfType<NodeOutcome.WaitingAction>().Single().Reason);
        b.Remote.Verify(r => r.EnablePullRequestAutoMergeAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        runs.Verify(s => s.TrySetPrAutoMergeAsync(It.IsAny<Guid>(), It.IsAny<PrAutoMerge?>(), It.IsAny<PrAutoMerge>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task A_PR_with_Merge_Ask_records_no_auto_merge_state()
    {
        var (b, runs) = AutoMergeNode(RemoteWorkItemPermissionState.Ask, _ => { });

        var outcomes = await b.RunAsync();

        Assert.Contains(outcomes, o => o is NodeOutcome.PrCreated);
        runs.Verify(s => s.TrySetPrAutoMergeAsync(It.IsAny<Guid>(), It.IsAny<PrAutoMerge?>(), It.IsAny<PrAutoMerge>(), It.IsAny<string?>()), Times.Never);
    }

    [Theory]
    [InlineData(null, PrAutoMerge.IldPending)]
    [InlineData(PrAutoMerge.Disarmed, PrAutoMerge.IldPending)]
    public async Task A_visit_to_an_open_PR_with_Merge_Allow_arms_auto_merge_that_the_first_visit_left_unarmed(PrAutoMerge? before, PrAutoMerge expected)
    {
        var (b, runs) = AutoMergeNode(RemoteWorkItemPermissionState.Allow, r =>
        {
            r.Setup(x => x.EnablePullRequestAutoMergeAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(false);
            r.Setup(x => x.GetPullRequestStatusAsync(It.IsAny<string>(), "42")).ReturnsAsync(RemotePrStatus.Open);
        });
        b.Run.PrUrl = "https://example.com/o/r/pull/42";
        b.Run.PrAutoMerge = before;

        var outcomes = await b.RunAsync();

        Assert.Equal(HumanFeedbackReasons.PrAwaitingMerge, outcomes.OfType<NodeOutcome.WaitingAction>().Single().Reason);
        runs.Verify(s => s.TrySetPrAutoMergeAsync(b.Run.Id, before, expected, It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task A_visit_to_a_closed_PR_with_Merge_Allow_arms_nothing()
    {
        var (b, runs) = AutoMergeNode(RemoteWorkItemPermissionState.Allow, r =>
            r.Setup(x => x.GetPullRequestStatusAsync(It.IsAny<string>(), "42")).ReturnsAsync(RemotePrStatus.Closed));
        b.Run.PrUrl = "https://example.com/o/r/pull/42";

        await b.RunAsync();

        runs.Verify(s => s.TrySetPrAutoMergeAsync(It.IsAny<Guid>(), It.IsAny<PrAutoMerge?>(), It.IsAny<PrAutoMerge>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task A_visit_whose_PR_state_cannot_be_read_arms_nothing_and_still_waits()
    {
        var (b, runs) = AutoMergeNode(RemoteWorkItemPermissionState.Allow, r =>
            r.Setup(x => x.GetPullRequestStatusAsync(It.IsAny<string>(), "42")).ThrowsAsync(new HttpRequestException("the provider is down")));
        b.Run.PrUrl = "https://example.com/o/r/pull/42";

        var outcomes = await b.RunAsync();

        Assert.Equal(HumanFeedbackReasons.PrAwaitingMerge, outcomes.OfType<NodeOutcome.WaitingAction>().Single().Reason);
        runs.Verify(s => s.TrySetPrAutoMergeAsync(It.IsAny<Guid>(), It.IsAny<PrAutoMerge?>(), It.IsAny<PrAutoMerge>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task A_fault_in_ILD_while_reading_the_PR_state_is_not_taken_for_an_unreadable_PR()
    {
        var (b, _) = AutoMergeNode(RemoteWorkItemPermissionState.Allow, r =>
            r.Setup(x => x.GetPullRequestStatusAsync(It.IsAny<string>(), "42")).ThrowsAsync(new InvalidCastException("a bug")));
        b.Run.PrUrl = "https://example.com/o/r/pull/42";

        await Assert.ThrowsAsync<InvalidCastException>(() => b.RunAsync());
    }

    [Fact]
    public async Task Revisiting_the_PR_node_of_a_Merge_Allow_item_leaves_its_auto_merge_state_alone()
    {
        var (b, runs) = AutoMergeNode(RemoteWorkItemPermissionState.Allow, r =>
            r.Setup(x => x.EnablePullRequestAutoMergeAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(false));
        b.Run.PrUrl = "https://example.com/o/r/pull/42";
        b.Run.PrAutoMerge = PrAutoMerge.IldFailed;

        var outcomes = await b.RunAsync();

        Assert.Contains(outcomes, o => o is NodeOutcome.WaitingAction);
        runs.Verify(s => s.TrySetPrAutoMergeAsync(It.IsAny<Guid>(), It.IsAny<PrAutoMerge?>(), It.IsAny<PrAutoMerge>(), It.IsAny<string?>()), Times.Never);
        b.Remote.Verify(r => r.EnablePullRequestAutoMergeAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Theory]
    [InlineData("CI failed on this build, twice")]
    [InlineData(null)]
    public async Task Re_entry_on_a_pr_edge_hands_the_next_node_a_reason(string? signalOutput)
    {
        // Whatever the signal carried is what the next node reads as
        // {{Node.Input}} — and a signal that carried nothing (a human
        // firing the edge from the feedback UI) falls back to the last polled
        // snapshot, so it says as much as the heartbeat would have.
        var b = new PrNodeBuilder(strictRemote: true);
        b.Run.PrUrl = ExistingPrUrl;
        b.Run.PrSnapshot = PrSnapshotJson.Serialize(new RemotePrSnapshot(
            "t", "b", "open", false, null, null, RemotePrCiStatus.Failed,
            new[] { new RemotePrCheck("build", "failure", "https://ci/build", "tsc: 3 errors", "991") },
            false, false, Array.Empty<RemotePrConversationEntry>(), DateTime.UtcNow));
        b.Run.ExternalActionResult = signalOutput ?? string.Empty;
        b.Run.ExternalActionResultType = ExternalActionResultType.Success;
        b.Run.ExternalActionEdgeName = LoopOutputs.OnCiFailed;

        var outcomes = await b.RunAsync();

        var success = outcomes.OfType<NodeOutcome.Success>().Single();
        Assert.Equal(EdgeType.Custom, success.Edge);
        Assert.Equal(LoopOutputs.OnCiFailed, success.EdgeName);
        Assert.False(string.IsNullOrWhiteSpace(success.Output));
        if (signalOutput is null)
            Assert.Contains("build", success.Output);
        else
            Assert.Equal(signalOutput, success.Output);
        // Re-entry must not re-announce the node or re-park it.
        Assert.DoesNotContain(outcomes, o => o is NodeOutcome.NodeStarting or NodeOutcome.WaitingAction);
    }

    [Fact]
    public async Task Re_entry_with_no_signal_text_and_no_snapshot_still_says_what_happened()
    {
        var b = new PrNodeBuilder(strictRemote: true);
        b.Run.PrUrl = ExistingPrUrl;
        b.Run.ExternalActionResult = string.Empty;
        b.Run.ExternalActionResultType = ExternalActionResultType.Success;
        b.Run.ExternalActionEdgeName = LoopOutputs.OnCiFailed;

        var outcomes = await b.RunAsync();

        Assert.Equal(PrNodeEdges.Describe(LoopOutputs.OnCiFailed),
            outcomes.OfType<NodeOutcome.Success>().Single().Output);
    }

    private static PrNodeBuilder PushNode(out string worktree, params string?[] pushErrors)
    {
        worktree = Path.Combine(Path.GetTempPath(), "ild-pr-retry-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(worktree);
        var path = worktree;
        var b = new PrNodeBuilder();
        b.RepositoryManager.Setup(m => m.HasUncommittedChangesAsync(path)).ReturnsAsync(false);
        b.RepositoryManager.Setup(m => m.GetCommitsAheadCountAsync(path, It.IsAny<string>())).ReturnsAsync(1);
        var calls = 0;
        b.RepositoryManager.Setup(m => m.PushAsync(path, It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<GitAuthOptions?>()))
            .ReturnsAsync(() =>
            {
                var error = pushErrors[Math.Min(calls++, pushErrors.Length - 1)];
                return (error is null, error);
            });
        b.Run.WorktreePath = path;
        ExpectCreatedPr(b.Remote);
        return b;
    }

    private static void VerifyPushes(PrNodeBuilder b, int times)
        => b.RepositoryManager.Verify(m => m.PushAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<GitAuthOptions?>()), Times.Exactly(times));

    private const string RulesError = "remote: fatal error in commit_refs_rules\n ! [remote rejected] 5d1d3f3 -> b (fatal error in commit_refs_rules)";

    [Fact]
    public async Task A_push_that_fails_transiently_twice_then_succeeds_creates_the_PR_without_failing()
    {
        var b = PushNode(out var worktree, RulesError, "error: RPC failed; HTTP 500", null);
        try
        {
            var outcomes = await b.RunAsync();

            Assert.DoesNotContain(outcomes, o => o is NodeOutcome.Fail);
            var retries = outcomes.OfType<NodeOutcome.Retrying>().ToList();
            Assert.Equal(new[] { 1, 2 }, retries.Select(r => r.Attempt));
            Assert.All(retries, r => Assert.Equal(3, r.MaxAttempts));
            Assert.Contains("commit_refs_rules", retries[0].Error);
            Assert.Contains(outcomes, o => o is NodeOutcome.PrCreated);
            Assert.Equal(HumanFeedbackReasons.PrAwaitingMerge, outcomes.OfType<NodeOutcome.WaitingAction>().Single().Reason);
            VerifyPushes(b, 3);
        }
        finally { Directory.Delete(worktree, recursive: true); }
    }

    [Theory]
    [InlineData("remote: error: GH013: Repository rule violations found")]
    [InlineData("remote: Invalid username or password.\nfatal: Authentication failed for 'https://github.com/o/r'")]
    [InlineData("! [rejected] b -> b (non-fast-forward)")]
    public async Task A_permanent_push_error_fails_on_the_first_attempt(string error)
    {
        var b = PushNode(out var worktree, error);
        try
        {
            var outcomes = await b.RunAsync();

            var fail = outcomes.OfType<NodeOutcome.Fail>().Single();
            Assert.Contains(error, fail.Reason);
            Assert.DoesNotContain(outcomes, o => o is NodeOutcome.Retrying);
            VerifyPushes(b, 1);
        }
        finally { Directory.Delete(worktree, recursive: true); }
    }

    [Fact]
    public async Task A_push_that_keeps_failing_transiently_fails_the_node_with_the_last_error()
    {
        var b = PushNode(out var worktree, "error: RPC failed; attempt 1", "error: RPC failed; attempt 2",
            "error: RPC failed; attempt 3", "error: RPC failed; attempt 4");
        try
        {
            var outcomes = await b.RunAsync();

            Assert.Equal(3, outcomes.OfType<NodeOutcome.Retrying>().Count());
            var fail = outcomes.OfType<NodeOutcome.Fail>().Single();
            Assert.Equal(EdgeType.OnFailure, fail.Edge);
            Assert.Contains("Failed to push branch", fail.Reason);
            Assert.Contains("attempt 4", fail.Reason);
            Assert.DoesNotContain(outcomes, o => o is NodeOutcome.PrCreated);
            VerifyPushes(b, 4);
        }
        finally { Directory.Delete(worktree, recursive: true); }
    }

    [Fact]
    public async Task A_Retry_After_that_would_pass_the_total_wait_limit_ends_the_retries_early()
    {
        // 170s is under the per-wait cap, but a second wait of it would take the step past five minutes.
        const string limited = "HTTP 429 (Retry-After: 170s): rate limited";
        var b = PushNode(out var worktree, limited);
        try
        {
            var outcomes = await b.RunAsync();

            var retry = Assert.Single(outcomes.OfType<NodeOutcome.Retrying>());
            Assert.Equal(TimeSpan.FromSeconds(170), retry.Delay);
            var fail = outcomes.OfType<NodeOutcome.Fail>().Single();
            Assert.Contains(limited, fail.Reason);
            VerifyPushes(b, 2);
        }
        finally { Directory.Delete(worktree, recursive: true); }
    }

    [Fact]
    public async Task A_5xx_from_PR_creation_is_retried_until_it_succeeds()
    {
        var b = new PrNodeBuilder();
        var calls = 0;
        b.Remote.Setup(r => r.CreatePullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(() => calls++ == 0
                ? new RemotePrResult(null, null, RemotePrStatus.Open, "HTTP 502")
                : new RemotePrResult(null, "https://example.com/o/r/pull/42", RemotePrStatus.Open, null));

        var outcomes = await b.RunAsync();

        Assert.DoesNotContain(outcomes, o => o is NodeOutcome.Fail);
        Assert.Single(outcomes.OfType<NodeOutcome.Retrying>());
        Assert.Equal("https://example.com/o/r/pull/42", outcomes.OfType<NodeOutcome.PrCreated>().Single().PrUrl);
    }

    [Fact]
    public async Task A_refused_PR_creation_that_is_not_transient_fails_without_retrying()
    {
        var b = new PrNodeBuilder();
        b.Remote.Setup(r => r.CreatePullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(new RemotePrResult(null, null, RemotePrStatus.Open, "HTTP 422"));

        var outcomes = await b.RunAsync();

        Assert.Equal("PR creation failed: HTTP 422", outcomes.OfType<NodeOutcome.Fail>().Single().Reason);
        Assert.DoesNotContain(outcomes, o => o is NodeOutcome.Retrying);
        b.Remote.Verify(r => r.CreatePullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Once);
    }
}
