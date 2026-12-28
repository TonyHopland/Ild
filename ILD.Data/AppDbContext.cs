using ILD.Data.Stores;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using ILD.Data.Enums;
using ILD.Data.Security;

namespace ILD.Data.Entities;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options)
    {
    }

    public DbSet<RemoteProvider> RemoteProviders => Set<RemoteProvider>();
    public DbSet<Repository> Repositories => Set<Repository>();
    public DbSet<LoopTemplate> LoopTemplates => Set<LoopTemplate>();
    public DbSet<LoopTemplateVersion> LoopTemplateVersions => Set<LoopTemplateVersion>();
    public DbSet<LoopNode> LoopNodes => Set<LoopNode>();
    public DbSet<LoopNodeEdge> LoopNodeEdges => Set<LoopNodeEdge>();

    public DbSet<LoopRun> LoopRuns => Set<LoopRun>();
    public DbSet<LoopRunNode> LoopRunNodes => Set<LoopRunNode>();
    public DbSet<AgentTerminalUsage> AgentTerminalUsages => Set<AgentTerminalUsage>();
    public DbSet<LoopRunAnalyticsBucket> LoopRunAnalyticsBuckets => Set<LoopRunAnalyticsBucket>();
    public DbSet<AdapterSessionSnapshot> AdapterSessionSnapshots => Set<AdapterSessionSnapshot>();
    public DbSet<AdapterSessionSnapshotChunk> AdapterSessionSnapshotChunks => Set<AdapterSessionSnapshotChunk>();
    public DbSet<LoopRunSessionBinding> LoopRunSessionBindings => Set<LoopRunSessionBinding>();
    public DbSet<LoopRunVariable> LoopRunVariables => Set<LoopRunVariable>();
    public DbSet<LoopRunVariableWrite> LoopRunVariableWrites => Set<LoopRunVariableWrite>();
    public DbSet<EventLog> EventLogs => Set<EventLog>();
    public DbSet<WorkItemStatusReason> WorkItemStatusReasons => Set<WorkItemStatusReason>();
    public DbSet<AiProvider> AiProviders => Set<AiProvider>();
    public DbSet<AiAgent> AiAgents => Set<AiAgent>();
    public DbSet<AiAgentTag> AiAgentTags => Set<AiAgentTag>();
    public DbSet<User> Users => Set<User>();
    public DbSet<UserSession> UserSessions => Set<UserSession>();
    public DbSet<AgentToken> AgentTokens => Set<AgentToken>();
    public DbSet<ExternalAgentGrant> ExternalAgentGrants => Set<ExternalAgentGrant>();
    public DbSet<ExternalAgentGrantActivity> ExternalAgentGrantActivities => Set<ExternalAgentGrantActivity>();
    public DbSet<UserPreference> UserPreferences => Set<UserPreference>();
    public DbSet<AppSetting> AppSettings => Set<AppSetting>();
    public DbSet<ChatSession> ChatSessions => Set<ChatSession>();
    public DbSet<ChatMessage> ChatMessages => Set<ChatMessage>();
    public DbSet<ActorSelectedWorkItem> ActorSelectedWorkItems => Set<ActorSelectedWorkItem>();
    public DbSet<ChatFollowedWorkItem> ChatFollowedWorkItems => Set<ChatFollowedWorkItem>();
    public DbSet<AgentAttachment> AgentAttachments => Set<AgentAttachment>();
    public DbSet<ChatWakeUp> ChatWakeUps => Set<ChatWakeUp>();
    public DbSet<ChatSettingChange> ChatSettingChanges => Set<ChatSettingChange>();
    public DbSet<ChatSchedule> ChatSchedules => Set<ChatSchedule>();
    public DbSet<ChatScheduleFiring> ChatScheduleFirings => Set<ChatScheduleFiring>();
    public DbSet<ChatUsage> ChatUsages => Set<ChatUsage>();
    public DbSet<ChatAnalyticsBucket> ChatAnalyticsBuckets => Set<ChatAnalyticsBucket>();
    public DbSet<NetworkPolicyEntry> NetworkPolicyEntries => Set<NetworkPolicyEntry>();
    public DbSet<NetworkLogEntry> NetworkLogEntries => Set<NetworkLogEntry>();
    public DbSet<NetworkForwardEntry> NetworkForwardEntries => Set<NetworkForwardEntry>();
    public DbSet<PackageFeed> PackageFeeds => Set<PackageFeed>();
    public DbSet<UserTool> UserTools => Set<UserTool>();
    public DbSet<RetiredToolInstall> RetiredToolInstalls => Set<RetiredToolInstall>();
    public DbSet<StoreHolding> StoreHoldings => Set<StoreHolding>();
    public DbSet<RepositoryPackageFeed> RepositoryPackageFeeds => Set<RepositoryPackageFeed>();
    public DbSet<GlobalVariable> GlobalVariables => Set<GlobalVariable>();
    public DbSet<Request> Requests => Set<Request>();
    public DbSet<CheckExecution> CheckExecutions => Set<CheckExecution>();
    public DbSet<CheckTestResult> CheckTestResults => Set<CheckTestResult>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        ConfigureIndexes(modelBuilder);
        ConfigureTimestamps(modelBuilder);
        ConfigureConstraints(modelBuilder);
        ConfigureEnumConversions(modelBuilder);
        ConfigureSecretProtection(modelBuilder);
        ConfigureTargetedOnlyColumns(modelBuilder);
    }

    /// <summary>
    /// The two pull-request columns that a tracked entity may never carry into
    /// an UPDATE: what a round intends to write on its pull request, and what it
    /// has been handed of the review.
    ///
    /// Both are contended. An agent queues an answer, a person drops one, the PR
    /// node claims the lot, the heartbeat records a delivery — all against a row
    /// the others are moving, so each change is a compare-and-set through the
    /// targeted writers. Those run as <c>ExecuteUpdate</c> and bypass the change
    /// tracker, which is what makes them safe.
    ///
    /// Anything else is not. A run loaded at the top of a heartbeat pass is
    /// tracked for the life of that scope, and the pass polls EVERY waiting run
    /// in one scope: saving run B then writes back whatever run A's instance
    /// happens to hold, seconds later, with no check — undoing a drop that
    /// landed in between. Excluding the column on one <c>UpdateRunAsync</c> call
    /// only covers the run passed to it, so the rule belongs here, once, where
    /// no call site can route around it. Insert still carries them; only updates
    /// are ignored.
    /// </summary>
    private void ConfigureTargetedOnlyColumns(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<LoopRun>()
            .Property(r => r.PrCommentQueue)
            .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
        modelBuilder.Entity<LoopRun>()
            .Property(r => r.PrCommentLedger)
            .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
        // Who merges a pull request is claimed the same way: the
        // heartbeat takes its one merge attempt by compare-and-set, and a stale
        // instance saved afterwards must not hand the attempt back.
        modelBuilder.Entity<LoopRun>()
            .Property(r => r.PrAutoMerge)
            .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
        modelBuilder.Entity<LoopRun>()
            .Property(r => r.PrAutoMergeError)
            .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
        modelBuilder.Entity<LoopRun>()
            .Property(r => r.PrMergeAttemptHead)
            .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
        // The commit a push is waiting for the forge to report is cleared by the
        // heartbeat that sees it; a stale instance saved afterwards must not restore it.
        modelBuilder.Entity<LoopRun>()
            .Property(r => r.PrPushedCommit)
            .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
        // A branch rename is requested by the API and applied by the engine, each through its own
        // targeted write; a run saved from a stale instance must not bring a cleared request back.
        modelBuilder.Entity<LoopRun>()
            .Property(r => r.PendingBranchName)
            .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
        modelBuilder.Entity<LoopRun>()
            .Property(r => r.BranchRenameNote)
            .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
        // The visit's agent session id is written mid-stream by a targeted update from
        // the adapter's own scope; the tracked row the engine completes the visit with
        // was loaded before it and must not write its null back.
        modelBuilder.Entity<LoopRunNode>()
            .Property(r => r.AiSessionId)
            .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
    }

    /// <summary>
    /// Transparently encrypts credential columns at rest via <see cref="SecretProtector"/>.
    /// When no encryption key is configured this is a passthrough, and legacy plaintext
    /// rows remain readable, so toggling the feature never breaks an existing database.
    /// Columns are widened to accommodate the encrypted envelope.
    /// </summary>
    private static void ConfigureSecretProtection(ModelBuilder modelBuilder)
    {
        var converter = new ValueConverter<string?, string?>(
            v => SecretProtector.Protect(v),
            v => SecretProtector.Unprotect(v));
        // For a provider or agent, so one value that cannot be decrypted does not take its row out: it says so, and
        // nothing is started with it (LaunchRefusal).
        var keeping = new ValueConverter<string?, string?>(
            v => SecretProtector.Protect(v),
            v => SecretProtector.UnprotectOrKeep(v));

        modelBuilder.Entity<RemoteProvider>(e =>
        {
            e.Property(r => r.ApiKey).HasConversion(converter).HasMaxLength(2048);
            e.Property(r => r.WebhookSecret).HasConversion(converter).HasMaxLength(1024);
        });

        modelBuilder.Entity<AiProvider>(e =>
        {
            e.Property(a => a.ApiKey).HasConversion(keeping).HasMaxLength(2048);
            // Settings holds MCP servers, whose environment and headers can be secrets; Config an API key.
            e.Property(a => a.Config).HasConversion(keeping);
            e.Property(a => a.Settings).HasConversion(keeping);
            e.Property(a => a.Unconverted).HasConversion(keeping);
        });

        modelBuilder.Entity<AiAgent>(e =>
        {
            e.Property(a => a.Settings).HasConversion(keeping);
            e.Property(a => a.Unconverted).HasConversion(keeping);
            e.Property(a => a.LegacyMcpServersJson).HasConversion(keeping);
            e.Property(a => a.LegacyOpencodeConfigJson).HasConversion(keeping);
        });

        modelBuilder.Entity<Repository>(e =>
        {
            // Custom .env holds uncommitted secrets; encrypt at rest like the
            // provider credentials. Widen well past the 16 KB plaintext cap so the
            // base64 encrypted envelope fits.
            e.Property(r => r.PreviewEnv).HasConversion(converter).HasMaxLength(24576);
        });

        modelBuilder.Entity<PackageFeed>(e =>
        {
            // The converter is typed for the nullable credential columns; the PAT is
            // required, so it goes through the untyped overload.
            e.Property(f => f.Pat).HasConversion((ValueConverter)converter).HasMaxLength(2048);
        });
    }

    private static void PermissionColumn(Microsoft.EntityFrameworkCore.Metadata.Builders.PropertyBuilder<WorkItemPermissionState> property, WorkItemPermissionState fallback)
        => property
            .HasConversion(v => v == WorkItemPermissionState.Allow ? "allow" : "ask", v => v == "allow" ? WorkItemPermissionState.Allow : WorkItemPermissionState.Ask)
            .HasMaxLength(8)
            // The default fills rows from before the column. No value of the enum is the sentinel, so an
            // explicit Ask or Allow is always written, never left to the default.
            .HasDefaultValue(fallback)
            .HasSentinel((WorkItemPermissionState)(-1));

    private static void ActorPermissionColumns<TOwner>(Microsoft.EntityFrameworkCore.Metadata.Builders.OwnedNavigationBuilder<TOwner, ActorPermissions> p)
        where TOwner : class
    {
        ActorStateColumn(p.Property(x => x.CreateWorkItems));
        ActorStateColumn(p.Property(x => x.EditWorkItems));
        ActorStateColumn(p.Property(x => x.ManageRuns));
        p.Property(x => x.Scope)
            .HasConversion(v => v.ToString().ToLowerInvariant(), v => Enum.Parse<ActorScope>(v, true))
            .HasMaxLength(8)
            .HasDefaultValue(ActorScope.Own)
            .HasSentinel((ActorScope)(-1));
    }

    // The default fills rows from before the column; no value of the enum is the sentinel, so an explicit state is always written.
    private static void ActorStateColumn(Microsoft.EntityFrameworkCore.Metadata.Builders.PropertyBuilder<ActorPermissionState> property)
        => property
            .HasConversion(v => v.ToString().ToLowerInvariant(), v => Enum.Parse<ActorPermissionState>(v, true))
            .HasMaxLength(8)
            .HasDefaultValue(ActorPermissionState.Off)
            .HasSentinel((ActorPermissionState)(-1));

    private void ConfigureEnumConversions(ModelBuilder modelBuilder)
    {
        // ADR-0047: stored as the lowercase words, as in JSON. The migration gives existing rows the table's defaults.
        modelBuilder.Entity<Repository>().OwnsOne(r => r.DefaultWorkItemPermissions, p =>
        {
            PermissionColumn(p.Property(x => x.OpenPr), WorkItemPermissionState.Allow);
            PermissionColumn(p.Property(x => x.Merge), WorkItemPermissionState.Ask);
            PermissionColumn(p.Property(x => x.PrComments), WorkItemPermissionState.Allow);
            PermissionColumn(p.Property(x => x.IssueComments), WorkItemPermissionState.Ask);
            PermissionColumn(p.Property(x => x.CreateWorkItems), WorkItemPermissionState.Allow);
        });
        modelBuilder.Entity<Repository>().Navigation(r => r.DefaultWorkItemPermissions).IsRequired();
        modelBuilder.Entity<ChatSession>().OwnsOne(c => c.Permissions, ActorPermissionColumns);
        modelBuilder.Entity<ChatSession>().Navigation(c => c.Permissions).IsRequired();
        modelBuilder.Entity<ExternalAgentGrant>().OwnsOne(g => g.Permissions, ActorPermissionColumns);
        modelBuilder.Entity<ExternalAgentGrant>().Navigation(g => g.Permissions).IsRequired();
        modelBuilder.Entity<ChatSchedule>().OwnsOne(s => s.Permissions, ActorPermissionColumns);
        modelBuilder.Entity<ChatSchedule>().Navigation(s => s.Permissions).IsRequired();
        // AI cost is money: fix the precision so Postgres stores a numeric(18,6)
        // rather than defaulting to a lossy/ambiguous column.
        modelBuilder.Entity<LoopRunNode>()
            .Property(rn => rn.CostUsd)
            .HasPrecision(18, 6);
        modelBuilder.Entity<LoopRunAnalyticsBucket>()
            .Property(b => b.TotalCostUsd)
            .HasPrecision(18, 6);
        modelBuilder.Entity<AgentTerminalUsage>()
            .Property(u => u.CostUsd)
            .HasPrecision(18, 6);
        modelBuilder.Entity<ChatUsage>()
            .Property(u => u.CostUsd)
            .HasPrecision(18, 6);
        modelBuilder.Entity<ChatAnalyticsBucket>()
            .Property(b => b.TotalCostUsd)
            .HasPrecision(18, 6);
        modelBuilder.Entity<ChatUsage>()
            .Property(u => u.Kind)
            .HasConversion<string>()
            .HasMaxLength(32);
        modelBuilder.Entity<LoopTemplate>()
            .Property(t => t.RecoveryPolicy)
            .HasConversion<string>()
            .HasMaxLength(128);
        modelBuilder.Entity<LoopRun>()
            .Property(r => r.RecoveryPolicy)
            .HasConversion<string>()
            .HasMaxLength(128);
        modelBuilder.Entity<LoopRun>()
            .Property(r => r.PrAutoMerge)
            .HasConversion<string>()
            .HasMaxLength(32);
        modelBuilder.Entity<NetworkPolicyEntry>()
            .Property(e => e.ListKind)
            .HasConversion<string>()
            .HasMaxLength(32);
        modelBuilder.Entity<NetworkLogEntry>()
            .Property(e => e.Decision)
            .HasConversion<string>()
            .HasMaxLength(32);
        modelBuilder.Entity<ChatSchedule>()
            .Property(s => s.RepositoryScope)
            .HasConversion<string>()
            .HasMaxLength(32);
        modelBuilder.Entity<ChatScheduleFiring>()
            .Property(f => f.Trigger)
            .HasConversion<string>()
            .HasMaxLength(32);
        modelBuilder.Entity<ChatScheduleFiring>()
            .Property(f => f.Outcome)
            .HasConversion<string>()
            .HasMaxLength(32);
    }

    private void ConfigureIndexes(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<RemoteProvider>(e =>
        {
            e.HasIndex(r => r.Name);
        });

        modelBuilder.Entity<Repository>(e =>
        {
            e.HasIndex(r => r.RemoteProviderId);
            e.HasIndex(r => r.Name);
        });

        modelBuilder.Entity<LoopTemplate>(e =>
        {
            e.HasIndex(l => l.Name);
        });

        modelBuilder.Entity<LoopTemplateVersion>(e =>
        {
            e.HasIndex(l => new { l.LoopTemplateId, l.VersionNumber }).IsUnique();
        });

        modelBuilder.Entity<LoopNode>(e =>
        {
            e.HasIndex(l => l.LoopTemplateVersionId);
        });

        modelBuilder.Entity<LoopNodeEdge>(e =>
        {
            e.HasIndex(l => new { l.SourceNodeId, l.TargetNodeId });
        });

        modelBuilder.Entity<LoopRun>(e =>
        {
            e.HasIndex(l => l.WorkItemId);
            e.HasIndex(l => l.LoopTemplateVersionId);
            e.HasIndex(l => l.Status);
            e.HasIndex(l => l.PrUrl);
            // One live run per work item, enforced where the race is: two starts
            // that both pass the engine's "is one active?" check must not both insert.
            // Each server numbers its own items, and a run from before runs named their server has none.
            // The filter is LoopRunStatus.Running (0) and WaitingHuman (4).
            e.HasIndex(l => l.WorkItemId, "IX_LoopRuns_WorkItemId_Active")
                .IsUnique()
                .HasFilter("\"Status\" IN (0, 4) AND \"ServerId\" IS NULL");
            e.HasIndex(l => new { l.WorkItemId, l.ServerId }, "IX_LoopRuns_WorkItemId_Server_Active")
                .IsUnique()
                .HasFilter("\"Status\" IN (0, 4) AND \"ServerId\" IS NOT NULL");
        });

        modelBuilder.Entity<LoopRunNode>(e =>
        {
            e.HasIndex(l => l.LoopRunId);
            e.HasIndex(l => l.LoopNodeId);
            e.HasIndex(l => l.Status);
        });

        modelBuilder.Entity<AgentTerminalUsage>(e =>
        {
            e.HasOne(u => u.LoopRun).WithMany(r => r.TerminalUsage).HasForeignKey(u => u.LoopRunId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(u => new { u.TerminalId, u.SessionId, u.Day }).IsUnique();
            e.HasIndex(u => u.LoopRunId);
            e.HasIndex(u => u.Day);
            e.HasQueryFilter(u => u.InputTokens != 0 || u.OutputTokens != 0 || (u.CostUsd ?? 0m) != 0m);
        });

        modelBuilder.Entity<LoopRunAnalyticsBucket>(e =>
        {
            e.HasIndex(b => new { b.BucketDate, b.LoopTemplateId, b.AiProvider }).IsUnique();
            e.HasIndex(b => b.BucketDate);
        });

        modelBuilder.Entity<AdapterSessionSnapshot>(e =>
        {
            // Surrogate key: the owner (LoopRun OR ChatSession) is nullable, so a
            // composite key over LoopRunId no longer works. Uniqueness per owner is
            // enforced by the two filtered indexes below.
            e.HasKey(s => s.Id);
            e.HasIndex(s => new { s.LoopRunId, s.AdapterName, s.SessionId })
                .IsUnique()
                .HasFilter(null);
            e.HasIndex(s => new { s.ChatSessionId, s.AdapterName, s.SessionId })
                .IsUnique()
                .HasFilter(null);
            // Legacy (remove with migration B): dropped once every deployment has converted its rows.
            e.Property<string?>(AdapterSessionSnapshot.LegacySessionJsonColumn);
        });

        modelBuilder.Entity<AdapterSessionSnapshotChunk>(e =>
        {
            e.HasKey(c => new { c.SnapshotId, c.Seq });
            e.HasOne<AdapterSessionSnapshot>()
                .WithMany()
                .HasForeignKey(c => c.SnapshotId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ChatSession>(e =>
        {
            // Retained history (ADR-0013): a user keeps many chats, so the index on
            // UserId is a non-unique lookup for the history list, not a one-per-user
            // constraint.
            e.HasIndex(c => c.UserId);
        });

        modelBuilder.Entity<ChatMessage>(e =>
        {
            e.HasIndex(m => new { m.ChatSessionId, m.Sequence });
        });

        modelBuilder.Entity<ActorSelectedWorkItem>(e =>
        {
            UniqueOnEachServer(e, "IX_ActorSelectedWorkItems_Chat", nameof(ActorSelectedWorkItem.ChatSessionId), nameof(ActorSelectedWorkItem.WorkItemId));
            UniqueOnEachServer(e, "IX_ActorSelectedWorkItems_Grant", nameof(ActorSelectedWorkItem.ExternalAgentGrantId), nameof(ActorSelectedWorkItem.WorkItemId));
            e.HasOne<ChatSession>().WithMany().HasForeignKey(i => i.ChatSessionId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<ExternalAgentGrant>().WithMany().HasForeignKey(i => i.ExternalAgentGrantId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AgentAttachment>(e => e.HasIndex(a => a.WorkItemId));

        modelBuilder.Entity<WorkItemStatusReason>(e =>
            UniqueOnEachServer(e, "IX_WorkItemStatusReasons_WorkItem", nameof(WorkItemStatusReason.WorkItemId)));

        modelBuilder.Entity<ChatFollowedWorkItem>(e =>
        {
            UniqueOnEachServer(e, "IX_ChatFollowedWorkItems_Chat", nameof(ChatFollowedWorkItem.ChatSessionId), nameof(ChatFollowedWorkItem.WorkItemId));
            e.HasIndex(i => i.WorkItemId);
            e.HasOne<ChatSession>().WithMany().HasForeignKey(i => i.ChatSessionId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ChatWakeUp>(e =>
        {
            e.HasIndex(w => new { w.ChatSessionId, w.DeliveredTurnId, w.CreatedAt });
            e.HasOne<ChatSession>().WithMany().HasForeignKey(w => w.ChatSessionId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ChatSettingChange>(e =>
        {
            e.HasIndex(c => new { c.ChatSessionId, c.At });
            e.HasOne<ChatSession>().WithMany().HasForeignKey(c => c.ChatSessionId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ChatSchedule>(e =>
        {
            e.HasIndex(s => s.UserId);
            e.HasIndex(s => new { s.Enabled, s.NextFireAt });
        });

        modelBuilder.Entity<ChatScheduleFiring>(e =>
        {
            e.HasIndex(f => new { f.ScheduleId, f.Sequence }).IsUnique();
            e.HasIndex(f => f.TurnId);
            e.HasIndex(f => f.Outcome);
        });

        modelBuilder.Entity<ChatUsage>(e =>
        {
            e.HasIndex(u => u.ChatSessionId);
            e.HasIndex(u => u.CreatedAt);
        });

        modelBuilder.Entity<ChatAnalyticsBucket>(e =>
        {
            e.HasIndex(b => b.BucketDate);
        });

        modelBuilder.Entity<LoopRunSessionBinding>(e =>
        {
            e.HasKey(s => new { s.LoopRunId, s.AdapterName, s.PlaceholderId });
            e.HasIndex(s => new { s.LoopRunId, s.AdapterName, s.SessionId });
        });

        modelBuilder.Entity<CheckExecution>(e =>
        {
            e.HasIndex(c => new { c.LoopRunId, c.Check, c.TreeHash, c.DefinitionHash });
        });

        modelBuilder.Entity<CheckTestResult>(e =>
        {
            e.HasIndex(r => r.CheckExecutionId);
            e.HasOne(r => r.CheckExecution)
                .WithMany(c => c.TestResults)
                .HasForeignKey(r => r.CheckExecutionId)
                .OnDelete(DeleteBehavior.Cascade);
            e.Property(r => r.Outcome).HasConversion<string>().HasMaxLength(16);
        });

        modelBuilder.Entity<LoopRunVariable>(e =>
        {
            e.HasKey(v => new { v.LoopRunId, v.Name });
        });

        modelBuilder.Entity<LoopRunVariableWrite>(e =>
        {
            e.HasIndex(w => new { w.LoopRunId, w.Name });
        });

        modelBuilder.Entity<EventLog>(e =>
        {
            e.HasIndex(e => new { e.LoopRunId, e.Id });
            e.HasIndex(e => e.Timestamp);
        });

        modelBuilder.Entity<AiProvider>(e =>
        {
            e.HasIndex(a => a.Name);
        });

        modelBuilder.Entity<AiAgent>(e =>
        {
            // Exactly one default agent: the store moves it, and this refuses a second.
            e.HasIndex(a => a.IsDefault).IsUnique().HasFilter("\"IsDefault\"");
            // Only a move changes it: a save that read the agent before a move must not undo it.
            e.Property(a => a.AiProviderId).IsConcurrencyToken();
        });

        modelBuilder.Entity<AiAgentTag>(e =>
        {
            // One holder per tag, enforced where the race is: two agents
            // saved at once with the same tag must not both keep it.
            e.HasIndex(t => t.NormalizedName).IsUnique();
        });

        modelBuilder.Entity<User>(e =>
        {
            e.HasIndex(u => u.Username).IsUnique();
        });

        modelBuilder.Entity<UserSession>(e =>
        {
            // Every authenticated request looks a session up by hash, so this is
            // the hot index; unique because two tokens hashing the same would be
            // a collision we want the database to refuse rather than resolve.
            e.HasIndex(s => s.TokenHash).IsUnique();
            // Non-unique: a user has one of these per signed-in device.
            e.HasIndex(s => s.UserId);
        });

        modelBuilder.Entity<AgentToken>(e =>
        {
            e.HasIndex(t => t.TokenHash).IsUnique();
            e.HasIndex(t => new { t.Source, t.SourceId });
        });

        modelBuilder.Entity<ExternalAgentGrant>(e =>
        {
            e.HasIndex(g => g.TokenHash).IsUnique();
            e.HasIndex(g => g.ExpiresAt);
        });

        modelBuilder.Entity<ExternalAgentGrantActivity>(e =>
        {
            e.HasIndex(a => new { a.GrantId, a.At });
            e.HasOne<ExternalAgentGrant>().WithMany().HasForeignKey(a => a.GrantId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AppSetting>(e =>
        {
            e.HasIndex(s => s.Key).IsUnique();
        });

        modelBuilder.Entity<UserPreference>(e =>
        {
            // One value per user and key; a deleted user takes their preferences along.
            e.HasIndex(p => new { p.UserId, p.Key }).IsUnique();
            e.HasOne(p => p.User).WithMany().HasForeignKey(p => p.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<NetworkPolicyEntry>(e =>
        {
            // One row per pattern, list and scope, enforced where the race is: two
            // concurrent "Add to whitelist" clicks must not both insert. Nulls are
            // NOT distinct here, or every global entry could be duplicated freely.
            e.HasIndex(p => new { p.ListKind, p.Host, p.AiProviderId, p.Installers })
                .IsUnique()
                .AreNullsDistinct(false);
        });

        modelBuilder.Entity<NetworkLogEntry>(e =>
        {
            e.HasIndex(l => new { l.Timestamp, l.Id });
            e.HasIndex(l => l.RunId);
            e.HasIndex(l => l.WorkItemId);
            e.HasIndex(l => l.ChatSessionId);
        });

        modelBuilder.Entity<NetworkForwardEntry>(e =>
        {
            // One listener per loopback port: two forwards on the same port would
            // leave whichever bound second permanently unreachable.
            e.HasIndex(f => f.LocalPort).IsUnique();
        });

        modelBuilder.Entity<PackageFeed>(e =>
        {
            // Repositories select feeds by name, so two feeds whose names differ
            // only in case would be one selection resolving to either.
            e.HasIndex(f => f.NormalizedName).IsUnique();
        });

        modelBuilder.Entity<UserTool>(e => e.HasIndex(t => t.Name).IsUnique());

        modelBuilder.Entity<RepositoryPackageFeed>(e =>
        {
            e.HasKey(s => new { s.RepositoryId, s.NormalizedName });
        });

        modelBuilder.Entity<GlobalVariable>(e =>
        {
            // Prompts look a global up by name ignoring case, so two names differing
            // only in case would be one placeholder resolving to either.
            e.HasIndex(g => g.NormalizedName).IsUnique();
        });

        modelBuilder.Entity<Request>(e =>
        {
            e.HasIndex(r => r.WorkItemId);
            e.HasIndex(r => new { r.RequesterKind, r.RequesterId });
            e.HasIndex(r => r.State);
            // One pending request per requester per target, enforced where the race is.
            UniqueOnEachServer(e, "IX_Requests_Requester_Target_Pending",
                [nameof(Request.RequesterKind), nameof(Request.RequesterId), nameof(Request.TargetKey)], "\"State\" = 'pending' AND ");
        });
    }

    private static void UniqueOnEachServer<T>(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<T> e, string name, params string[] columns)
        where T : class, IOfWorkItemServer
        => UniqueOnEachServer(e, name, columns, string.Empty);

    // PostgreSQL holds nulls distinct, so the rows that name no server need an index of their own.
    private static void UniqueOnEachServer<T>(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<T> e, string name, string[] columns, string filter)
        where T : class, IOfWorkItemServer
    {
        e.HasIndex(columns, name).IsUnique().HasFilter(filter + "\"ServerId\" IS NULL");
        e.HasIndex([.. columns, nameof(IOfWorkItemServer.ServerId)], name + "_Server").IsUnique().HasFilter(filter + "\"ServerId\" IS NOT NULL");
    }

    private void ConfigureTimestamps(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<RemoteProvider>(e =>
        {
            e.Property(r => r.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<Repository>(e =>
        {
            e.Property(r => r.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<LoopTemplate>(e =>
        {
            e.Property(l => l.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<LoopTemplateVersion>(e =>
        {
            e.Property(l => l.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<LoopNode>(e =>
        {
            e.Property(l => l.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<LoopNodeEdge>(e =>
        {
            e.Property(l => l.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<LoopRun>(e =>
        {
            e.Property(l => l.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<AdapterSessionSnapshot>(e =>
        {
            e.Property(s => s.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<LoopRunSessionBinding>(e =>
        {
            e.Property(s => s.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<LoopRunVariable>(e =>
        {
            e.Property(v => v.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<AiProvider>(e =>
        {
            e.Property(a => a.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<AiAgent>(e =>
        {
            e.Property(a => a.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<AiAgentTag>(e =>
        {
            e.Property(t => t.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<User>(e =>
        {
            e.Property(u => u.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<UserSession>(e =>
        {
            e.Property(s => s.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            e.Property(s => s.LastSeenAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<ChatSession>(e =>
        {
            e.Property(c => c.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<ChatMessage>(e =>
        {
            e.Property(m => m.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<ChatSchedule>(e =>
        {
            e.Property(s => s.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<NetworkPolicyEntry>(e =>
        {
            e.Property(p => p.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<NetworkForwardEntry>(e =>
        {
            e.Property(f => f.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });
    }

    private void ConfigureConstraints(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<LoopNodeEdge>()
            .HasOne(e => e.SourceNode)
            .WithMany(n => n.OutgoingEdges)
            .HasForeignKey(e => e.SourceNodeId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<LoopNodeEdge>()
            .HasOne(e => e.TargetNode)
            .WithMany(n => n.IncomingEdges)
            .HasForeignKey(e => e.TargetNodeId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<LoopRunNode>()
            .HasOne(rn => rn.LoopRun)
            .WithMany(lr => lr.RunNodes)
            .HasForeignKey(rn => rn.LoopRunId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<AdapterSessionSnapshot>()
            .HasOne(s => s.LoopRun)
            .WithMany()
            .HasForeignKey(s => s.LoopRunId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<AdapterSessionSnapshot>()
            .HasOne(s => s.ChatSession)
            .WithMany()
            .HasForeignKey(s => s.ChatSessionId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<ChatMessage>()
            .HasOne(m => m.ChatSession)
            .WithMany(c => c.Messages)
            .HasForeignKey(m => m.ChatSessionId)
            .OnDelete(DeleteBehavior.Cascade);

        // A schedule and the chats it started outlive each other: deleting either
        // only unlinks it.
        modelBuilder.Entity<ChatSession>()
            .HasOne(c => c.Schedule)
            .WithMany()
            .HasForeignKey(c => c.ScheduleId)
            .OnDelete(DeleteBehavior.SetNull);

        modelBuilder.Entity<ChatScheduleFiring>()
            .HasOne(f => f.Schedule)
            .WithMany()
            .HasForeignKey(f => f.ScheduleId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<ChatScheduleFiring>()
            .HasOne<ChatSession>()
            .WithMany()
            .HasForeignKey(f => f.ChatSessionId)
            .OnDelete(DeleteBehavior.SetNull);

        modelBuilder.Entity<LoopRunSessionBinding>()
            .HasOne(s => s.LoopRun)
            .WithMany()
            .HasForeignKey(s => s.LoopRunId)
            .OnDelete(DeleteBehavior.Cascade);

        // A run's events are its timeline: they go with the run and never before it.
        modelBuilder.Entity<EventLog>()
            .HasOne(e => e.LoopRun)
            .WithMany(lr => lr.EventLogs)
            .HasForeignKey(e => e.LoopRunId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<LoopRunVariable>()
            .HasOne(v => v.LoopRun)
            .WithMany(lr => lr.Variables)
            .HasForeignKey(v => v.LoopRunId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<CheckExecution>()
            .HasOne(c => c.LoopRun)
            .WithMany()
            .HasForeignKey(c => c.LoopRunId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<CheckExecution>()
            .Property(c => c.State)
            .HasConversion<string>()
            .HasMaxLength(32);

        modelBuilder.Entity<LoopRunVariableWrite>()
            .HasOne(w => w.LoopRun)
            .WithMany()
            .HasForeignKey(w => w.LoopRunId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<UserSession>()
            .HasOne(s => s.User)
            .WithMany()
            .HasForeignKey(s => s.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        // A provider-scoped entry that outlived its provider would silently turn
        // into a global one, widening the whitelist; it goes with the provider.
        modelBuilder.Entity<NetworkPolicyEntry>()
            .HasOne(p => p.AiProvider)
            .WithMany()
            .HasForeignKey(p => p.AiProviderId)
            .OnDelete(DeleteBehavior.Cascade);

        // A provider that repositories keep their issues on is not deleted from under them.
        modelBuilder.Entity<Repository>()
            .HasOne<RemoteProvider>()
            .WithMany()
            .HasForeignKey(r => r.IssueProviderId)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<Repository>()
            .HasMany(r => r.PackageFeeds)
            .WithOne(s => s.Repository)
            .HasForeignKey(s => s.RepositoryId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<AiAgent>()
            .HasOne(a => a.AiProvider)
            .WithMany()
            .HasForeignKey(a => a.AiProviderId)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<AiAgent>()
            .HasMany(a => a.Tags)
            .WithOne(t => t.AiAgent)
            .HasForeignKey(t => t.AiAgentId)
            .OnDelete(DeleteBehavior.Cascade);
    }

    private void TouchUpdatedAt()
    {
        var now = DateTime.UtcNow;
        foreach (var entry in ChangeTracker.Entries<IHasUpdatedAt>())
        {
            if (entry.State == EntityState.Modified)
                entry.Entity.UpdatedAt = now;
        }
    }

    /// <summary>
    /// Strip the NUL (U+0000) character from every string property being written.
    /// NUL is the one character a PostgreSQL <c>text</c>/<c>varchar</c> column
    /// cannot store, so a value carrying it — e.g. a coding-agent CLI's raw
    /// terminal output forwarded verbatim — makes <c>SaveChanges</c> throw a
    /// <c>DbUpdateException</c> and crashes the run before its result is recorded.
    /// Scrubbing at the save boundary is the backstop that keeps any single bad
    /// value from taking down a save, regardless of which code path produced it.
    /// </summary>
    private void ScrubNullChars()
    {
        foreach (var entry in ChangeTracker.Entries())
        {
            if (entry.State != EntityState.Added && entry.State != EntityState.Modified)
                continue;
            foreach (var property in entry.Properties)
            {
                if (property.CurrentValue is string value && value.IndexOf('\0') >= 0)
                    property.CurrentValue = WithoutNul(value);
            }
        }
    }

    /// <summary>
    /// <paramref name="value"/> as PostgreSQL text can hold it. Writers that go
    /// past SaveChanges, such as <c>ExecuteUpdate</c>, miss the save-time scrub
    /// and must apply this themselves.
    /// </summary>
    public static string WithoutNul(string value) => value.Replace("\0", string.Empty);

    /// <summary>
    /// Enforce the "a Running run has not completed" invariant at the save
    /// boundary: <see cref="LoopRun.CompletedAt"/> is only ever stamped at a
    /// terminal transition (Complete/Fail/Cancel/Crash), so a run that is
    /// <see cref="LoopRunStatus.Running"/> while carrying a completion timestamp
    /// is in the impossible "completed yet running" state — e.g. a retry/resume
    /// that flipped a finished run back to Running without clearing the stamp.
    /// Clearing it here, rather than only in each transition, makes the
    /// contradiction unpersistable whatever code path produced it (see issue
    /// #39). Mirrors <see cref="ScrubNullChars"/>: a single guard at the write
    /// boundary is the backstop no individual caller can bypass.
    /// </summary>
    private void EnforceLoopRunInvariants()
    {
        foreach (var entry in ChangeTracker.Entries<LoopRun>())
        {
            if (entry.State != EntityState.Added && entry.State != EntityState.Modified)
                continue;
            var run = entry.Entity;
            if (run.Status == LoopRunStatus.Running && run.CompletedAt is not null)
                run.CompletedAt = null;
        }
    }

    private void StampServer()
    {
        var rows = WithoutServer();
        if (rows.Count == 0) return;
        var runIds = RunsOf(rows);
        Stamp(rows, this.ServerIdValue().FirstOrDefault(),
            runIds.Count == 0 ? [] : LoopRuns.AsNoTracking().Where(r => runIds.Contains(r.Id)).ToDictionary(r => r.Id, r => r.ServerId));
    }

    private async Task StampServerAsync(CancellationToken ct)
    {
        var rows = WithoutServer();
        if (rows.Count == 0) return;
        var runIds = RunsOf(rows);
        Stamp(rows, await this.ServerIdValue().FirstOrDefaultAsync(ct),
            runIds.Count == 0 ? [] : await LoopRuns.AsNoTracking().Where(r => runIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.ServerId, ct));
    }

    private List<IWorkItemRecord> WithoutServer()
        => ChangeTracker.Entries<IWorkItemRecord>()
            .Where(e => e.State == EntityState.Added && e.Entity is { ServerId: null, IsAboutAnItem: true })
            .Select(e => e.Entity)
            .ToList();

    private static List<Guid> RunsOf(IReadOnlyList<IWorkItemRecord> rows)
        => rows.Select(r => r.MadeForRun).OfType<Guid>().Distinct().ToList();

    private static void Stamp(IReadOnlyList<IWorkItemRecord> rows, string? serverInUse, Dictionary<Guid, Guid?> runs)
    {
        Guid? inUse = Guid.TryParse(serverInUse, out var id) ? id : null;
        foreach (var row in rows)
            row.ServerId = (row.MadeForRun is { } run ? runs.GetValueOrDefault(run) : null) ?? inUse;
    }

    public override int SaveChanges()
    {
        TouchUpdatedAt();
        ScrubNullChars();
        EnforceLoopRunInvariants();
        return base.SaveChanges();
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        TouchUpdatedAt();
        ScrubNullChars();
        EnforceLoopRunInvariants();
        StampServer();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        TouchUpdatedAt();
        ScrubNullChars();
        EnforceLoopRunInvariants();
        return base.SaveChangesAsync(cancellationToken);
    }

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        TouchUpdatedAt();
        ScrubNullChars();
        EnforceLoopRunInvariants();
        await StampServerAsync(cancellationToken);
        return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }
}
