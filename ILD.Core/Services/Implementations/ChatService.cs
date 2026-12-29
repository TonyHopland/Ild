using ILD.Core.Documentation;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Implementations.Network;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Isolated;
using ILD.Core.Services.RunHosts.Local;
using ILD.Core.Services.Remote;
using ILD.Data;
using ILD.Data.Analytics;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ILD.Core.Services.Implementations;

/// <summary>
/// Standalone chat orchestrator (ADR-0010). The thin turn wrapper in
/// <see cref="ExecuteTurnAsync"/> replaces the graph plumbing of the AI node
/// executor: it synthesizes an <see cref="AgentExecutionContext"/> over the
/// session's scratch directory and drives the bound adapter session directly.
///
/// Context-aware chat (ADR-0011): each turn carries an ambient, per-turn Chat
/// Context — the open work item id, and (when it has an active run and the
/// session holds a filesystem grant) that run's worktree path. The id is pushed
/// into the model context via a small prompt preamble; the worktree is reached
/// by absolute path through an extra allowed directory, never by relocating the
/// agent's working directory off its durable scratch dir.
///
/// A turn resumes the provider's agent session rather than replaying our own
/// transcript, so the preamble is only ambient from ILD's side — every copy it
/// sends stays in the agent's history. Anything constant therefore goes in once
/// per session as a <see cref="SessionBriefings">briefing</see> and is pullable
/// afterwards (the loop guide via <c>get_loop_authoring_guide</c>, the name the
/// preamble itself uses); only genuinely per-turn state rides the prompt every
/// turn.
/// </summary>
public sealed class ChatService : IChatService
{
    private readonly AppDbContext _db;
    private readonly IProviderStore _providers;
    private readonly IAgentAdapterRegistry _registry;
    private readonly IChatNotifier _notifier;
    private readonly ChatOptions _options;
    private readonly ILoopRunStore _runs;
    private readonly IChatLoopScratchpad _loopScratchpad;
    private readonly ChatCloneCoordinator _chatClones;
    private readonly IWorkItemManager _workItems;
    private readonly ILogger<ChatService> _log;
    private readonly IChatTitleScheduler _titles;
    private readonly IChatScheduleNotifier _schedules;
    private readonly ClaudeProjectFolders _claudeProjects;
    private readonly IEgressPolicy _egressPolicy;

    private readonly IRunChatFolders _runHost;
    private readonly IAgentTokenService _agentTokens;
    private readonly ChatPreparations _preparations;
    private readonly IChatFollowService _follows;
    private readonly IAiUsageLeases _leases;

    public ChatService(
        AppDbContext db,
        IProviderStore providers,
        IAgentAdapterRegistry registry,
        IChatNotifier notifier,
        ChatOptions options,
        ILoopRunStore runs,
        IChatLoopScratchpad loopScratchpad,
        ChatCloneCoordinator chatClones,
        IRunChatFolders runHost,
        IWorkItemManager workItems,
        IChatTitleScheduler titles,
        IChatScheduleNotifier schedules,
        ClaudeProjectFolders claudeProjects,
        IEgressPolicy egressPolicy,
        IAgentTokenService agentTokens,
        ChatPreparations preparations,
        IChatFollowService follows,
        IAiUsageLeases leases,
        // Optional: diagnostics only, no rule depends on it.
        ILogger<ChatService>? log = null)
    {
        _leases = leases;
        _follows = follows;
        _preparations = preparations;
        _runHost = runHost;
        _agentTokens = agentTokens;
        _db = db;
        _providers = providers;
        _registry = registry;
        _notifier = notifier;
        _options = options;
        _runs = runs;
        _loopScratchpad = loopScratchpad;
        _chatClones = chatClones;
        _workItems = workItems;
        _log = log ?? NullLogger<ChatService>.Instance;
        _titles = titles;
        _schedules = schedules;
        _claudeProjects = claudeProjects;
        _egressPolicy = egressPolicy;
    }

    public async Task<IReadOnlyList<ChatSessionSummaryView>> ListForUserAsync(string userId, CancellationToken ct = default)
    {
        // Lightweight history rows only — no transcripts. Newest activity first so
        // the most recently used chats top the list.
        var server = await _db.WorkItemServerIdAsync(ct);
        var requests = _db.Requests.OfServer(server);
        var follows = _db.ChatFollowedWorkItems.OfServer(server);
        return await _db.ChatSessions.AsNoTracking()
            .Where(c => c.UserId == userId)
            .OrderByDescending(c => c.UpdatedAt ?? c.CreatedAt)
            .Select(c => new ChatSessionSummaryView(
                c.Id,
                c.Name,
                c.CreatedAt,
                c.UpdatedAt,
                c.LastReadSequence != null && _db.ChatMessages.Any(m =>
                    m.ChatSessionId == c.Id && m.Role == "assistant" && m.Sequence > c.LastReadSequence),
                c.IsFavorite,
                c.ScheduleId,
                c.Schedule != null ? c.Schedule.Name : null,
                IsBusy: false,
                Permissions: c.Permissions,
                NeedsYou: requests.Any(r =>
                    r.RequesterKind == RequesterKinds.Chat && r.RequesterId == c.Id && r.State == RequestStates.Pending),
                FollowedCount: follows.Count(f => f.ChatSessionId == c.Id),
                OverrideWorkItemPermissions: c.OverrideWorkItemPermissions))
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<Guid>> SearchForUserAsync(string userId, string query, CancellationToken ct = default)
    {
        // Contains translates to instr/strpos rather than LIKE, so % and _ match literally.
        var term = query.ToLowerInvariant();
        return await _db.ChatSessions.AsNoTracking()
            .Where(c => c.UserId == userId && _db.ChatMessages.Any(m =>
                m.ChatSessionId == c.Id && m.Content.ToLower().Contains(term)))
            .OrderByDescending(c => c.UpdatedAt ?? c.CreatedAt)
            .Select(c => c.Id)
            .ToListAsync(ct);
    }

    public async Task<bool> SetFavoriteAsync(string userId, Guid sessionId, bool favorite, CancellationToken ct = default)
        => await _db.ChatSessions
            .Where(c => c.Id == sessionId && c.UserId == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.IsFavorite, favorite), ct) > 0;

    public async Task<bool> MarkReadAsync(string userId, Guid sessionId, int sequence, CancellationToken ct = default)
    {
        if (!await RaiseReadMarkerAsync(userId, sessionId, sequence, ct)) return false;
        await _notifier.UnreadChangedAsync(userId, sessionId);
        return true;
    }

    /// <summary>
    /// Raise the user's read marker on the chat to <paramref name="sequence"/>, never
    /// lowering it, straight in the database so no tracked copy of the session can
    /// write an older value back over a concurrent raise. Returns whether it moved.
    /// </summary>
    private async Task<bool> RaiseReadMarkerAsync(string userId, Guid sessionId, int sequence, CancellationToken ct)
        => await _db.ChatSessions
            .Where(c => c.Id == sessionId
                && c.UserId == userId
                && (c.LastReadSequence == null || c.LastReadSequence < sequence))
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.LastReadSequence, sequence), ct) > 0;

    public async Task<bool> RenameAsync(string userId, Guid sessionId, string name, CancellationToken ct = default)
    {
        var renamed = await _db.ChatSessions
            .Where(c => c.Id == sessionId && c.UserId == userId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.Name, name)
                .SetProperty(c => c.TitleSource, ChatTitleSource.Manual), ct) > 0;
        if (renamed) await _notifier.TitleChangedAsync(userId, sessionId);
        return renamed;
    }

    public async Task<ActorPermissionsView?> GetPermissionsAsync(string userId, Guid sessionId, CancellationToken ct = default)
        => await _db.ChatSessions.AsNoTracking().Where(c => c.Id == sessionId && c.UserId == userId)
            .Select(c => new { c.Permissions, c.OverrideWorkItemPermissions }).FirstOrDefaultAsync(ct) is { } row
            ? new ActorPermissionsView(row.Permissions, await ActorSelectedLists.IdsAsync(_db, ActorKey.Chat(sessionId), ct), row.OverrideWorkItemPermissions)
            : null;

    public async Task<bool> UpdateSettingsAsync(string userId, Guid sessionId, ChatSettingsUpdate update, CancellationToken ct = default)
    {
        if (update.Permissions is { } patch && !patch.IsDefined())
            throw new InvalidOperationException("Unknown permission state or scope.");
        var key = ActorKey.Chat(sessionId);
        var add = await ActorSelectedLists.ValidIdsAsync(_workItems, update.AddWorkItemIds);
        var remove = ActorSelectedLists.Clean(update.RemoveWorkItemIds);

        // One transaction, so a change is never applied without its transcript line. The row is read inside it, so the patch
        // is applied to what is stored now and not to a copy another change has since moved on.
        await using var transaction = await _db.Database.BeginTransactionAsync(ct);

        var session = await _db.ChatSessions.AsNoTracking()
            .Where(c => c.Id == sessionId && c.UserId == userId)
            .Select(c => new { c.Permissions, c.ToolAllowlistCsv, c.ProviderType, c.OverrideWorkItemPermissions })
            .FirstOrDefaultAsync(ct);
        if (session is null) return false;

        // Only the repositories key is touched; the other stored tools stay as they are. Repository access works through
        // the ild tool's MCP server, so it can be turned on only for a chat that has it.
        string? newTools = null;
        var stored = AiToolCatalog.ParseAllowlist(session.ToolAllowlistCsv);
        var hasRepositories = stored.Contains(AiToolCatalog.Repositories, StringComparer.OrdinalIgnoreCase);
        if (update.Repositories is { } wantRepositories && wantRepositories != hasRepositories)
        {
            if (!wantRepositories)
                newTools = string.Join(',', stored.Where(k => !string.Equals(k, AiToolCatalog.Repositories, StringComparison.OrdinalIgnoreCase)));
            else if (!stored.Contains(AiToolCatalog.Ild, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException("Repositories needs the chat's ild tool.");
            else
                newTools = string.Join(',', stored.Append(AiToolCatalog.Repositories));
        }

        var newPermissions = update.Permissions?.AppliedTo(session.Permissions) is { } applied && !applied.SameAs(session.Permissions) ? applied : null;
        var changes = new List<ChatSettingChange>();
        var at = DateTime.UtcNow;

        // Written straight to the row, never through a tracked copy, so a turn running
        // now cannot save an older value back over it, and the next check reads the new one.
        if (newPermissions is not null)
        {
            // Only the columns that change, so another change to a different one is not written back over.
            var old = session.Permissions;
            await _db.ChatSessions.Where(c => c.Id == sessionId).ExecuteUpdateAsync(s =>
            {
                if (newPermissions.CreateWorkItems != old.CreateWorkItems) s.SetProperty(c => c.Permissions.CreateWorkItems, newPermissions.CreateWorkItems);
                if (newPermissions.EditWorkItems != old.EditWorkItems) s.SetProperty(c => c.Permissions.EditWorkItems, newPermissions.EditWorkItems);
                if (newPermissions.ManageRuns != old.ManageRuns) s.SetProperty(c => c.Permissions.ManageRuns, newPermissions.ManageRuns);
                if (newPermissions.Scope != old.Scope) s.SetProperty(c => c.Permissions.Scope, newPermissions.Scope);
            }, ct);
            changes.AddRange(ActorPermissionChanges.Between(session.Permissions, newPermissions).Select(c => Change(c.Setting, c.OldValue, c.NewValue)));
        }
        if (update.OverrideWorkItemPermissions is { } newOverride && newOverride != session.OverrideWorkItemPermissions)
        {
            await _db.ChatSessions.Where(c => c.Id == sessionId)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.OverrideWorkItemPermissions, newOverride), ct);
            changes.Add(Change("Override work item permissions", session.OverrideWorkItemPermissions ? "Allow" : "Off", newOverride ? "Allow" : "Off"));
        }
        if (newTools is not null)
        {
            await _db.ChatSessions.Where(c => c.Id == sessionId)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.ToolAllowlistCsv, newTools), ct);
            changes.Add(Change("Repositories", hasRepositories ? "Allow" : "Off", hasRepositories ? "Off" : "Allow"));
        }

        if (add.Count > 0 || remove.Count > 0)
        {
            var (before, added, removed) = await ActorSelectedLists.ChangeAsync(_db, key, add, remove, at, ct);
            if (added.Count > 0 || removed.Count > 0)
                changes.Add(Change("Selected list", ListName(before), ListName(before.Except(removed).Concat(added))));
        }

        if (changes.Count == 0) return true;
        _db.ChatSettingChanges.AddRange(changes);
        await _db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        // A narrower scope, or an item taken off the list, may leave follows the chat can no longer hold (ADR-0043).
        if (newPermissions is not null || remove.Count > 0)
            await _follows.DropUncoveredAsync(sessionId, ct);
        await _notifier.SettingsChangedAsync(userId, sessionId);
        return true;

        ChatSettingChange Change(string setting, string oldValue, string newValue) => new()
        {
            Id = Guid.NewGuid(),
            ChatSessionId = sessionId,
            At = at,
            Setting = setting,
            OldValue = oldValue,
            NewValue = newValue,
        };
    }

    private static string ListName(IEnumerable<string> items)
        => items.ToList() is { Count: > 0 } list ? string.Join(", ", list) : "none";

    private Task<IReadOnlyList<ChatItemView>> ItemViewsAsync(IReadOnlyList<string> workItemIds)
        => ChatItemViews.ForAsync(_workItems, workItemIds, _log);

    public async Task<ChatSessionView?> GetByIdAsync(string userId, Guid sessionId, CancellationToken ct = default)
    {
        // Scope by userId as well as id so one user can never resume another's chat.
        var session = await _db.ChatSessions.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == sessionId && c.UserId == userId, ct);
        if (session is null) return null;

        var messages = await _db.ChatMessages.AsNoTracking()
            .Where(m => m.ChatSessionId == session.Id)
            .OrderBy(m => m.Sequence)
            .ThenBy(m => m.CreatedAt)
            .ToListAsync(ct);

        var selected = await (await _db.ActorSelectedWorkItems.AsNoTracking().OfThisServerAsync(_db, ct))
            .Where(i => i.ChatSessionId == session.Id)
            .OrderBy(i => i.AddedAt).ThenBy(i => i.WorkItemId)
            .ToListAsync(ct);
        var changes = await _db.ChatSettingChanges.AsNoTracking()
            .Where(c => c.ChatSessionId == session.Id)
            .OrderBy(c => c.At)
            .ToListAsync(ct);

        var agentMissing = !await _db.AiAgents.AnyAsync(a => a.Id == session.AiAgentId, ct);
        return ToView(session, messages) with
        {
            AgentMissing = agentMissing,
            AgentReplaceable = agentMissing && _registry.GetTraits(session.ProviderType).SupportsSessionResume,
            SelectedItems = await ItemViewsAsync(selected.Select(i => i.WorkItemId).ToList()),
            FollowedItems = await _follows.ListAsync(session.Id, ct),
            SettingChanges = changes.Select(c => new ChatSettingChangeView(c.Id, c.Setting, c.OldValue, c.NewValue, c.At)).ToList(),
        };
    }

    public Task<bool> ExistsForUserAsync(string userId, Guid sessionId, CancellationToken ct = default)
        => _db.ChatSessions.AsNoTracking().AnyAsync(c => c.Id == sessionId && c.UserId == userId, ct);

    public Task<string?> GetOwnerAsync(Guid sessionId, CancellationToken ct = default)
        => _db.ChatSessions.AsNoTracking().Where(c => c.Id == sessionId).Select(c => (string?)c.UserId).FirstOrDefaultAsync(ct);

    // Only a provider type that resumes a session can carry a chat on with another agent.
    private string AgentDeletedMessage(string providerType)
        => _registry.GetTraits(providerType).SupportsSessionResume
            ? "This chat's agent has been deleted. Pick another agent to carry on, or start a new chat."
            : "This chat's agent has been deleted. Start a new chat.";

    public async Task<string?> AgentMissingMessageAsync(Guid sessionId, CancellationToken ct = default)
    {
        var type = await _db.ChatSessions.AsNoTracking()
            .Where(c => c.Id == sessionId && !_db.AiAgents.Any(a => a.Id == c.AiAgentId))
            .Select(c => c.ProviderType)
            .FirstOrDefaultAsync(ct);
        return type is null ? null : AgentDeletedMessage(type);
    }

    public async Task<bool> ReplaceAgentAsync(string userId, Guid sessionId, Guid agentId, CancellationToken ct = default)
    {
        var session = await _db.ChatSessions.AsNoTracking()
            .Where(c => c.Id == sessionId && c.UserId == userId)
            .Select(c => new { c.AiAgentId, c.ProviderType })
            .FirstOrDefaultAsync(ct);
        if (session is null) return false;
        if (await AgentMissingMessageAsync(sessionId, ct) is null)
            throw new InvalidOperationException("A chat keeps its agent for as long as the agent exists.");
        var agent = await _providers.ReadAiAgentAsync(agentId)
            ?? throw new InvalidOperationException("That agent no longer exists.");
        if (!string.Equals(agent.AiProvider!.Type, session.ProviderType, StringComparison.OrdinalIgnoreCase)
            || !_registry.GetTraits(session.ProviderType).SupportsSessionResume)
            throw new InvalidOperationException("This chat cannot continue on that agent. Start a new chat.");

        await _db.ChatSessions
            .Where(c => c.Id == sessionId && c.AiAgentId == session.AiAgentId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.AiAgentId, agentId), ct);
        await _notifier.SettingsChangedAsync(userId, sessionId);
        return true;
    }

    public Task<ChatSessionView> StartAsync(string userId, Guid aiProviderId, bool repositories, CancellationToken ct = default)
        => StartAsync(userId, aiProviderId, repositories, ActorPermissions.ForNewChat(), null, false, ct);

    public async Task<ChatSessionView> StartAsync(
        string userId, Guid aiProviderId, bool repositories,
        ActorPermissions permissions, IReadOnlyList<string>? selectedWorkItemIds, bool overrideWorkItemPermissions, CancellationToken ct = default)
    {
        var selectedIds = await ActorSelectedLists.ValidIdsAsync(_workItems, selectedWorkItemIds);

        var agent = await _providers.GetAiAgentByIdAsync(aiProviderId)
            ?? throw new InvalidOperationException($"AI agent {aiProviderId} not found");
        var provider = agent.AiProvider!;

        // Fail fast if no adapter handles the provider type.
        _ = _registry.ResolveForProvider(provider);

        // Every chat gets the base tools its provider type supports; Repositories is added beside ild (it works through the ild MCP server).
        var normalizedTools = AiToolCatalog.NormalizeSelectedToolKeys(_registry.GetTraits(provider.Type), AiToolCatalog.ChatTools).ToList();
        if (repositories && normalizedTools.Contains(AiToolCatalog.Ild, StringComparer.OrdinalIgnoreCase))
            normalizedTools.Add(AiToolCatalog.Repositories);

        var id = Guid.NewGuid();
        var scratchPath = _runHost.ChatFolderPath(id, _options.ScratchRoot);

        var session = new ChatSession
        {
            Id = id,
            UserId = userId,
            AiAgentId = agent.Id,
            ProviderType = provider.Type,
            ToolAllowlistCsv = string.Join(',', normalizedTools),
            Permissions = permissions.Copy(),
            OverrideWorkItemPermissions = overrideWorkItemPermissions,
            ScratchPath = scratchPath,
        };
        _db.ChatSessions.Add(session);
        var addedAt = DateTime.UtcNow;
        _db.ActorSelectedWorkItems.AddRange(selectedIds.Select(wi => new ActorSelectedWorkItem
        {
            Id = Guid.NewGuid(),
            ChatSessionId = id,
            WorkItemId = wi,
            AddedAt = addedAt,
        }));
        await _db.SaveChangesAsync(ct);

        _preparations.Begin(id, token => _runHost.CreateChatFolderAsync(id, _options.ScratchRoot, token));

        return ToView(session, Array.Empty<ChatMessage>()) with { SelectedItems = await ItemViewsAsync(selectedIds.ToList()) };
    }

    public Task ExecuteTurnAsync(Guid chatSessionId, Guid turnId, string userMessage, CancellationToken ct)
        => ExecuteTurnAsync(chatSessionId, turnId, userMessage, openWorkItemId: null, openLoopDocument: null, openSettingsSection: null, ct);

    public Task ExecuteTurnAsync(Guid chatSessionId, Guid turnId, string userMessage, string? openWorkItemId, string? openLoopDocument, string? openSettingsSection, CancellationToken ct)
        => ExecuteTurnAsync(chatSessionId, turnId, userMessage, openWorkItemId, openLoopDocument, openSettingsSection, ChatMessageRole.User, ct);

    public Task ExecuteEventTurnAsync(Guid chatSessionId, Guid turnId, string eventText, CancellationToken ct)
        => ExecuteTurnAsync(chatSessionId, turnId, eventText, openWorkItemId: null, openLoopDocument: null, openSettingsSection: null, ChatMessageRole.Event, ct);

    private async Task ExecuteTurnAsync(Guid chatSessionId, Guid turnId, string userMessage, string? openWorkItemId, string? openLoopDocument, string? openSettingsSection, string role, CancellationToken ct)
    {
        var session = await _db.ChatSessions.FirstOrDefaultAsync(c => c.Id == chatSessionId, ct);
        if (session is null) return;

        // Stash the live loop document for this turn, overwriting any prior entry
        // (a null/empty document clears it). The agent reads it back through the
        // get_current_loop tool — only the "loop editor is open" flag below enters
        // the model context unprompted.
        _loopScratchpad.Set(chatSessionId, openLoopDocument is null ? null : LoopDocumentUpgrader.Upgrade(openLoopDocument));

        var nextSeq = await NextSequenceAsync(chatSessionId, ct);

        // The tracked copy is only told what is stored: were Name marked modified,
        // the turn's SaveChanges would write it back over a rename landing mid-turn.
        // An event turn (ADR-0043) is not something the operator said, so it names no chat.
        if (nextSeq == 0 && role != ChatMessageRole.Event)
        {
            var name = ChatTitles.Fallback(userMessage);
            var named = await _db.ChatSessions
                .Where(c => c.Id == chatSessionId && c.Name == null)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.Name, name), ct) > 0;
            if (named)
            {
                var stored = _db.Entry(session).Property(c => c.Name);
                stored.CurrentValue = name;
                stored.OriginalValue = name;
            }
        }

        // An event turn (ADR-0043) is recorded under the role 'event', so the transcript shows it as a system
        // event rather than as something the operator wrote, and under its turn's id, which is how the wake-up
        // dispatcher tells that this turn saved it.
        // Persist the human's verbatim message only — the Chat Context preamble is
        // never part of OUR transcript. It is not transient for the model, though:
        // a turn resumes the provider's session, so whatever the preamble carries
        // stays in the agent's history for the rest of that session. That is why the
        // static half is delivered once per session and not per turn (#27).
        var userEntry = await AppendMessageAsync(chatSessionId, role, userMessage, interrupted: false, nextSeq,
            role == ChatMessageRole.Event ? turnId : null, ct);

        // Whoever sends has seen the chat up to their own message, so only a reply
        // landing after it can make the chat unread. That can clear a dot another of
        // the owner's windows is showing, so a raise hints like a mark-read does.
        if (await RaiseReadMarkerAsync(session.UserId, chatSessionId, userEntry.Sequence, CancellationToken.None))
            await _notifier.UnreadChangedAsync(session.UserId, chatSessionId);
        await _notifier.MessageAppendedAsync(chatSessionId, turnId, ToView(userEntry));

        // Claimed before the wait, so that the agent of an accepted turn is not deleted under it.
        AiAgentLaunch? begun;
        try
        {
            begun = await _providers.GetAiAgentByIdAsync(session.AiAgentId) is { } bound
                ? await AiAgentLaunch.BeginAsync(_providers, _leases, bound, ct)
                : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await FinalizeAssistantAsync(session, turnId, nextSeq + 1, string.Empty, interrupted: true, session.CurrentSessionId, ct);
            return;
        }
        catch (Exception ex)
        {
            var reason = $"The chat's agent could not be started: {ex.Message}";
            await FinalizeAssistantAsync(session, turnId, nextSeq + 1, reason, interrupted: false, session.CurrentSessionId, ct);
            await EndScheduledFiringAsync(session, turnId, reason);
            return;
        }
        using var launch = begun;

        try
        {
            await _preparations.WaitAsync(chatSessionId, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await FinalizeAssistantAsync(session, turnId, nextSeq + 1, string.Empty, interrupted: true, newSessionId: null, ct);
            return;
        }
        catch (IOException ex)
        {
            var reason = $"The chat's container could not be prepared: {ex.Message}";
            await FinalizeAssistantAsync(session, turnId, nextSeq + 1, reason, interrupted: false, newSessionId: null, ct);
            await EndScheduledFiringAsync(session, turnId, reason);
            return;
        }

        if (PredatesContainersException.Applies(_runHost, session.ScratchPath))
        {
            await FinalizeAssistantAsync(session, turnId, nextSeq + 1, PredatesContainersException.Text, interrupted: false, newSessionId: null, ct);
            await EndScheduledFiringAsync(session, turnId, PredatesContainersException.Text);
            return;
        }

        if (launch is null)
        {
            var deleted = AgentDeletedMessage(session.ProviderType);
            await FinalizeAssistantAsync(session, turnId, nextSeq + 1,
                deleted, interrupted: false, newSessionId: null, ct);
            await EndScheduledFiringAsync(session, turnId, deleted);
            return;
        }
        var agent = launch.Agent;
        var provider = AiAgentSettings.Merge(agent, _registry.GetTraits(agent.AiProvider!.Type).ExtraCliArgs);

        IAgentAdapter adapter;
        try
        {
            adapter = _registry.ResolveForProvider(provider)();
        }
        catch (Exception ex)
        {
            await FinalizeAssistantAsync(session, turnId, nextSeq + 1,
                $"No adapter for provider type '{provider.Type}': {ex.Message}", interrupted: false, newSessionId: null, ct);
            await EndScheduledFiringAsync(session, turnId, $"No adapter for provider type '{provider.Type}': {ex.Message}");
            return;
        }

        var tools = AiToolCatalog.ParseAllowlist(session.ToolAllowlistCsv);

        // Resolve the ambient per-turn Chat Context (ADR-0011): a preamble naming
        // the open work item that is pushed into the model context, plus the
        // active-run worktree path granted as an extra allowed directory when the
        // session also holds a filesystem grant.
        //
        // The loop authoring guide is the one part of the preamble that is neither
        // per-turn nor small, so it is delivered once per agent session instead of
        // once per turn (#27): a turn resumes the provider's session rather than
        // replaying our own transcript, so a copy sent on an earlier turn is still
        // in front of the agent. Keyed on the session that holds it, so a session
        // that is rebound or forked is briefed again rather than left without it.
        var loopEditor =
            string.IsNullOrWhiteSpace(openLoopDocument) ? LoopEditorContext.Closed
            : SessionBriefings.IsDelivered(
                session.DeliveredBriefings, SessionBriefings.LoopAuthoring, session.CurrentSessionId)
                ? LoopEditorContext.Briefed
                : LoopEditorContext.NeedsBriefing;

        var (contextPreamble, additionalAllowedDirectories) =
            await BuildChatContextAsync(openWorkItemId, loopEditor, openSettingsSection, tools, session.ScratchPath);

        WorkItemView? openItem = null;
        if (!string.IsNullOrWhiteSpace(openWorkItemId))
        {
            try { openItem = await _workItems.GetWorkItemAsync(openWorkItemId); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { _log.LogWarning(ex, "The open work item {WorkItemId} could not be read for the permissions block", openWorkItemId); }
        }

        var promptForAgent = string.Join("\n\n", new[]
        {
            PermissionsPrompt.ForActor(session.Permissions, openItem, session.OverrideWorkItemPermissions),
            contextPreamble,
            userMessage,
        }.Where(part => part is not null));

        var runContext = new LoopRunContext(
            LoopRunId: session.Id,
            WorkItemId: string.Empty,
            WorkItemTitle: string.Empty,
            WorkItemDescription: string.Empty,
            WorktreePath: session.ScratchPath,
            BranchName: string.Empty,
            EventLogSummary: new List<string>(),
            PreviousNodeOutput: null);

        var streamed = new System.Text.StringBuilder();
        string? capturedSessionId = null;

        var toolGroups = session.Permissions.ToolGroups();
        var agentCtx = new AgentExecutionContext(
            provider,
            promptForAgent,
            runContext,
            ExecutionCount: 0,
            Cancel: ct,
            ProgressCallback: async chunk =>
            {
                streamed.Append(chunk);
                await _notifier.TurnProgressAsync(chatSessionId, turnId, chunk);
            },
            OnProviderRetry: (attempt, maxAttempts) => _notifier.TurnRetryingAsync(chatSessionId, turnId, attempt, maxAttempts),
            ToolAllowlist: tools,
            SessionId: session.CurrentSessionId,
            IncomingSessionId: session.CurrentSessionId,
            ManageSession: true,
            OnSessionId: sid => capturedSessionId = sid,
            ForkFromSessionId: null,
            ChatSessionId: session.Id,
            AdditionalAllowedDirectories: additionalAllowedDirectories,
            NetworkMode: await _egressPolicy.LaunchModeAsync(CancellationToken.None),
            ToolGroups: string.Join(',', toolGroups));

        NodeExecutionResult result;
        IssuedAgentToken? agentToken = null;
        try
        {
            agentToken = await _agentTokens.IssueAsync(AgentTokenSource.Chat, session.Id, ct: ct);
            result = await adapter.ExecuteAsync(agentCtx with { AgentApiToken = agentToken?.Token });
        }
        catch (OperationCanceledException)
        {
            result = NodeExecutionResult.Fail("interrupted");
        }
        catch (Exception ex)
        {
            result = NodeExecutionResult.Fail(ex.Message);
        }
        finally
        {
            if (agentToken is not null)
                await _agentTokens.RevokeAsync(agentToken.TokenId, CancellationToken.None);
        }

        var interrupted = ct.IsCancellationRequested;
        string content;
        if (interrupted)
            content = streamed.ToString();
        else if (result.Success)
            content = string.IsNullOrEmpty(result.Output) ? streamed.ToString() : result.Output!;
        else
            content = AdapterFailureText.WithoutCliTag(!string.IsNullOrWhiteSpace(result.Output) ? result.Output : result.Error) ?? string.Empty;

        // This turn's OWN binding, which is not the same thing as the session the
        // turn ends on: newSessionId below falls back to the binding we were already
        // resuming, so a turn that never reached an agent still ends on one. Every
        // adapter failure path returns no session id (the claude launch failing, the
        // process throwing before it started, ExecuteAsync throwing above), so a null
        // here is precisely "the prompt did not land".
        var boundThisTurn = result.SessionId ?? capturedSessionId;
        var newSessionId = boundThisTurn ?? session.CurrentSessionId;

        // Only a turn that reached the agent can have left the guide with it. Using
        // newSessionId here instead would record a briefing that never arrived
        // whenever the agent failed to launch on an already-bound session, and no
        // later turn would ever brief that session again. Erring this way costs one
        // redundant copy; erring the other way is silent and permanent.
        if (loopEditor == LoopEditorContext.NeedsBriefing && boundThisTurn is not null)
            session.DeliveredBriefings = SessionBriefings.Record(
                session.DeliveredBriefings, SessionBriefings.LoopAuthoring, boundThisTurn);

        // An interrupted or failed turn's usage still counts: the provider billed what it ran.
        (TokenUsage, string)? spent = result.Usage is { HasData: true } usage ? (usage, agent.Name) : null;
        await FinalizeAssistantAsync(session, turnId, nextSeq + 1, content, interrupted, newSessionId, ct, spent);

        // A stopped turn is recorded by whoever started it, which the runner tells.
        if (!interrupted)
            await EndScheduledFiringAsync(session, turnId, result.Success ? null : AdapterFailureText.WithoutCliTag(result.Error) ?? "The agent failed.");

        // Whether the turn succeeded is known only here: a failed turn's reply may be
        // stored as the CLI's output, indistinguishable from an answer. Not awaited: a
        // title model never holds up the turn.
        if (!interrupted && result.Success && await MayTitleAsync(session.Id))
            _ = _titles.Schedule(session.Id, openWorkItemId, nextSeq + 1);
    }

    /// <summary>Whether the chat is still on its fallback title, within its title attempts.</summary>
    private async Task<bool> MayTitleAsync(Guid chatSessionId)
    {
        var stored = await _db.AppSettings.AsNoTracking()
            .Where(s => s.Key == AppSettingKeys.ChatTitleMaxAttempts)
            .Select(s => s.Value)
            .FirstOrDefaultAsync(CancellationToken.None);
        var maxAttempts = int.TryParse(stored, out var n) ? n : AppSettingKeys.DefaultChatTitleMaxAttempts;
        return await _db.ChatSessions.AsNoTracking().AnyAsync(
            c => c.Id == chatSessionId
                && c.TitleSource == ChatTitleSource.Fallback
                && _db.ChatMessages.Count(m => m.ChatSessionId == c.Id && m.Role == "user") <= maxAttempts,
            CancellationToken.None);
    }

    /// <summary>
    /// Build the per-turn Chat Context (ADR-0011): a small preamble pushed into the
    /// model context, and the extra allowed directories granting access to the open
    /// work item's active-run worktree. Returns <c>(null, null)</c> when nothing is
    /// open. The worktree path is granted only when BOTH a filesystem grant is held
    /// AND the open item has an active (non-terminal) run with a worktree on disk;
    /// otherwise the agent gets the id-only preamble and scratch access alone. When
    /// <paramref name="loopEditor"/> is open, the preamble names it as a thin pointer
    /// — the agent reads/edits the loop via the
    /// <c>get_current_loop</c>/<c>update_current_loop</c> tools — and, on the turn
    /// that first briefs an agent session, carries the constant brief and authoring
    /// guide as well. Everything else here is per-turn state by nature and is
    /// rebuilt on each call.
    /// </summary>
    private async Task<(string? Preamble, IReadOnlyList<string>? AllowedDirectories)> BuildChatContextAsync(
        string? openWorkItemId, LoopEditorContext loopEditor, string? openSettingsSection, IReadOnlyList<string> tools, string chatScratchPath)
    {
        var hasWorkItem = !string.IsNullOrWhiteSpace(openWorkItemId);
        var settings = openSettingsSection is null ? null : SettingsSections.All.GetValueOrDefault(openSettingsSection);
        if (!hasWorkItem && loopEditor == LoopEditorContext.Closed && settings is null)
            return (null, null);

        var lines = new List<string> { "[Chat Context]" };
        IReadOnlyList<string>? allowedDirectories = null;

        if (hasWorkItem)
        {
            lines.Add(
                $"The user currently has work item {openWorkItemId} open in the UI. Use the ILD tools "
                + "(e.g. get_workitem, the preview controls) with this work item id to inspect or act on it.");

            // Filesystem access must be granted on the session before exposing any
            // worktree path — without a read/write/execute tool the directory grant
            // would be inert anyway.
            var hasFilesystemGrant = tools.Any(t =>
                string.Equals(t, AiToolCatalog.Read, StringComparison.OrdinalIgnoreCase)
                || string.Equals(t, AiToolCatalog.Write, StringComparison.OrdinalIgnoreCase)
                || string.Equals(t, AiToolCatalog.Execute, StringComparison.OrdinalIgnoreCase));

            if (hasFilesystemGrant)
            {
                // Active run only (ADR-0011): finished-run worktrees are kept on disk
                // per ADR-0008 but are not exposed to the chat.
                var activeRun = await _runs.GetActiveByWorkItemAsync(openWorkItemId!);
                var worktreePath = activeRun?.WorktreePath;
                if (!string.IsNullOrWhiteSpace(worktreePath))
                {
                    if (!_runHost.ChatSeesWorktree(worktreePath, chatScratchPath))
                    {
                        var note = "Its active run runs in an isolated container, so its worktree cannot be read or edited from this chat.";
                        if (!string.IsNullOrWhiteSpace(activeRun!.BranchName))
                            note += $" To look at the run's code, call clone_repository with the run's branch `{activeRun.BranchName}`; this only has what the run has pushed.";
                        lines.Add(note);
                    }
                    else if (await _runHost.DirectoryExistsAsync(worktreePath))
                    {
                        lines.Add($"Its active run's worktree is checked out at: {worktreePath}");
                        lines.Add("You may read and edit files there directly with your filesystem tools using that absolute path.");
                        allowedDirectories = new[] { worktreePath };
                    }
                }
            }
        }

        if (settings is not null)
            lines.Add($"The user has Settings → {settings.Label} open in the UI. Its get_ild_documentation topic is {settings.Topic}.");

        switch (loopEditor)
        {
            case LoopEditorContext.NeedsBriefing:
                lines.Add(LoopEditorBrief);
                lines.Add(LoopAuthoringGuide.Text);
                break;
            case LoopEditorContext.Briefed:
                lines.Add(LoopEditorReminder);
                break;
        }

        return (string.Join("\n", lines), allowedDirectories);
    }

    /// <summary>
    /// What the Loop Editor half of the Chat Context owes a turn. The two underlying
    /// facts — whether an editor is open, and whether this agent session already
    /// holds the guide — are not independent: "brief now" is meaningless with no
    /// editor open. One value makes that combination unrepresentable rather than
    /// merely unused.
    /// </summary>
    private enum LoopEditorContext
    {
        /// <summary>No Loop Editor open: the loop half of the preamble is skipped.</summary>
        Closed,

        /// <summary>Open, and this agent session already holds the guide: pointer only.</summary>
        Briefed,

        /// <summary>Open, and this agent session does not hold the guide yet: full brief.</summary>
        NeedsBriefing,
    }

    /// <summary>
    /// The full loop-editor brief, delivered on the turn that first opens the Loop
    /// Editor in an agent session and immediately followed by
    /// <see cref="LoopAuthoringGuide.Text"/>. Both are constant for the session's
    /// life, so they are pushed once into the resumed agent session rather than
    /// re-sent per turn; <see cref="LoopEditorReminder"/> carries the per-turn state
    /// afterwards.
    /// </summary>
    private const string LoopEditorBrief =
        "The user has a loop open in the Loop Editor. Call get_current_loop to read it as the "
        + "ild-loop-template/v2 document, in which every node declares its outputs once in "
        + "config.outputs. To EDIT it, prefer the targeted tools — they change only "
        + "what you name (never corrupting an unrelated node) and each returns a synchronous ack "
        + "{ applied, matchCount, validationErrors }: use get_loop_node + edit_loop_node_field for a "
        + "prompt/config tweak (plain-text find-and-replace, the server handles JSON escaping; "
        + "old_string must match exactly once), set_loop_node_field to overwrite a whole field "
        + "(outputs, matchRules, cases, toolAllowlist and assignments take a JSON array), and "
        + "edit_loop_file for structural nudges (edges, ids). update_current_loop (full replacement) "
        + "is a last resort. Every edit applies to the live canvas immediately but is transient — only "
        + "the human can save. The authoring guide below is sent once for this session; call "
        + "get_loop_authoring_guide to read it again at any point.";

    /// <summary>
    /// The standing per-turn line for a Loop Editor that is open but has already been
    /// briefed. Whether an editor is open at all is per-turn state, so something must
    /// travel every turn — this is the thin pointer ADR-0011 asks for, and it names
    /// the tool that pulls the guide back, so dropping the guide from the per-turn
    /// channel does not put it out of reach.
    /// </summary>
    private const string LoopEditorReminder =
        "The user has a loop open in the Loop Editor. Read it with get_current_loop and change it "
        + "with the targeted loop tools; edits reach the live canvas immediately but are transient — "
        + "only the human can save. Call get_loop_authoring_guide for the loop model (ild-loop-template/v2, "
        + "with outputs declared in config.outputs), the field semantics and the save-time graph rules.";

    public async Task<bool> DeleteAsync(string userId, Guid sessionId, CancellationToken ct = default)
    {
        // Scope by userId so a delete can only ever touch the caller's own chat.
        var session = await _db.ChatSessions.FirstOrDefaultAsync(c => c.Id == sessionId && c.UserId == userId, ct);
        if (session is null) return false;
        return await DeleteSessionAsync(session, ct);
    }

    public async Task<IReadOnlyList<Guid>> ListInactiveAsync(DateTime cutoff, CancellationToken ct = default)
        => await Inactive(cutoff).AsNoTracking().Select(c => c.Id).ToListAsync(ct);

    public async Task<bool> DeleteIfInactiveAsync(Guid sessionId, DateTime cutoff, CancellationToken ct = default)
    {
        var session = await Inactive(cutoff).FirstOrDefaultAsync(c => c.Id == sessionId, ct);
        if (session is null) return false;
        return await DeleteSessionAsync(session, ct, unlessStarred: true);
    }

    /// <summary>
    /// Every user's chats that are not starred and whose newest message, or with
    /// none their creation, is before <paramref name="cutoff"/>.
    /// </summary>
    private IQueryable<ChatSession> Inactive(DateTime cutoff)
        => _db.ChatSessions.Where(c => !c.IsFavorite
            && (_db.ChatMessages.Where(m => m.ChatSessionId == c.Id).Max(m => (DateTime?)m.CreatedAt) ?? c.CreatedAt) < cutoff);

    /// <summary>
    /// The one hard-delete, for every caller. Returns whether the row was deleted:
    /// false when it was already gone, or, with <paramref name="unlessStarred"/>, when
    /// the chat is starred by the time it is deleted — starring does not take the
    /// chat's turn gate. A chat kept that way has lost its pi files, as after a
    /// failed delete.
    /// </summary>
    private async Task<bool> DeleteSessionAsync(ChatSession session, CancellationToken ct, bool unlessStarred = false)
    {
        // The pi extension holds the ILD API token and nothing can find it once the
        // row is gone, so it goes first: a failure throws and keeps the chat, and
        // deleting it again retries. What the agent left in its own pi directories
        // is cleared too, but never holds the delete up.
        await _preparations.SettleAsync(session.Id);
        await AgentRunFiles.DeleteAsync(session.Id, ct);
        await _agentTokens.RevokeAllForAsync(AgentTokenSource.Chat, session.Id, ct);

        // Messages and adapter snapshots cascade-delete and schedule firings unlink
        // via their FKs; the usage moves into the analytics archive in the same
        // commit; the loop scratchpad is in-memory only, so drop its entry explicitly.
        bool removed;
        try
        {
            removed = await ArchiveAndRemoveAsync(session.Id, unlessStarred, ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // An analytics clear removed usage rows this delete was about to move.
            _db.ChangeTracker.Clear();
            removed = await ArchiveAndRemoveAsync(session.Id, unlessStarred, ct);
        }
        if (!removed) return false;
        _loopScratchpad.Clear(session.Id);

        // An unread chat takes its dot with it, in every window of the owner's.
        await _notifier.UnreadChangedAsync(session.UserId, session.Id);

        // A clone the chat's agent asked for would otherwise go on writing into the
        // scratch folder below, or recreate it, after it is removed. Only after the
        // row is gone: a clone call starting later is refused by finding it gone.
        await _chatClones.StopForDeletedChatAsync(session.Id);

        // Best-effort scratch-dir removal: nothing chat-local should remain, but a
        // leftover directory must never fail the hard-delete. The agent writes the
        // scratch dir, so it is cleared without trusting it: a link it planted is unlinked,
        // never followed, and its read-only folders are opened first.
        try
        {
            if (!string.IsNullOrEmpty(session.ScratchPath))
                await _runHost.DeleteAsync([session.ScratchPath], CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception) { }

        // Claude Code's transcripts of the chat, whose copies went with the row.
        await _claudeProjects.DeleteForAsync(session.ScratchPath, CancellationToken.None);
        return true;
    }

    private async Task<bool> ArchiveAndRemoveAsync(Guid sessionId, bool unlessStarred, CancellationToken ct)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync(ct);
        await ChatUsageLedger.ArchiveAsync(_db, sessionId, ct);
        await _db.SaveChangesAsync(ct);
        var removed = await _db.ChatSessions
            .Where(c => c.Id == sessionId && (!unlessStarred || !c.IsFavorite))
            .ExecuteDeleteAsync(ct);
        if (removed == 0) return false;
        await transaction.CommitAsync(ct);
        return true;
    }

    private async Task FinalizeAssistantAsync(
        ChatSession session, Guid turnId, int sequence, string content, bool interrupted, string? newSessionId, CancellationToken ct,
        (TokenUsage Usage, string Provider)? spent = null)
    {
        var assistant = new ChatMessage
        {
            Id = Guid.NewGuid(),
            ChatSessionId = session.Id,
            Role = "assistant",
            Content = content,
            Interrupted = interrupted,
            Sequence = sequence,
            CreatedAt = DateTime.UtcNow,
        };
        _db.ChatMessages.Add(assistant);

        if (spent is (var usage, var provider))
            await ChatUsageLedger.AddAsync(_db, session.Id, session.ScheduleId, assistant.Id,
                ChatUsageKind.Turn, usage, provider, CancellationToken.None);

        session.CurrentSessionId = newSessionId;
        session.UpdatedAt = DateTime.UtcNow;

        // Persist transcript even on interrupt: cancellation is the expected path,
        // not an error, so honor it with CancellationToken.None.
        await _db.SaveChangesAsync(CancellationToken.None);

        // The turn's own end is announced by whoever started it, not here: only the
        // runner can name the turn, and only it sees a turn that ends without this
        // method running at all (a chat deleted while its turn was streaming).
        await _notifier.MessageAppendedAsync(session.Id, turnId, ToView(assistant));
        await _notifier.UnreadChangedAsync(session.UserId, session.Id);
    }

    /// <summary>
    /// Records how the turn went on the Schedule Firing that started it, if one did:
    /// Completed when <paramref name="failure"/> is null, else Failed with it. Only
    /// this service knows whether the agent succeeded.
    /// </summary>
    private async Task EndScheduledFiringAsync(ChatSession session, Guid turnId, string? failure)
    {
        var running = _db.ChatScheduleFirings
            .Where(f => f.TurnId == turnId && f.Outcome == ChatScheduleFiringOutcome.Running);
        var scheduleId = await running.Select(f => (Guid?)f.ScheduleId).FirstOrDefaultAsync(CancellationToken.None);
        if (scheduleId is null) return;

        var outcome = failure is null ? ChatScheduleFiringOutcome.Completed : ChatScheduleFiringOutcome.Failed;
        // An adapter's error can carry raw terminal output, and this update bypasses
        // the save-time NUL scrub that Postgres needs.
        var reason = failure is null ? null : ChatScheduleFiring.ClipReason(ChatTitles.WithoutNul(failure));
        var ended = await running.ExecuteUpdateAsync(s => s
            .SetProperty(f => f.Outcome, outcome)
            .SetProperty(f => f.Reason, reason), CancellationToken.None);
        if (ended > 0)
            await _schedules.SchedulesChangedAsync(session.UserId, scheduleId.Value);
    }

    private async Task<ChatMessage> AppendMessageAsync(
        Guid chatSessionId, string role, string content, bool interrupted, int sequence, Guid? id, CancellationToken ct)
    {
        var message = new ChatMessage
        {
            Id = id ?? Guid.NewGuid(),
            ChatSessionId = chatSessionId,
            Role = role,
            Content = content,
            Interrupted = interrupted,
            Sequence = sequence,
            CreatedAt = DateTime.UtcNow,
        };
        _db.ChatMessages.Add(message);
        await _db.SaveChangesAsync(ct);
        return message;
    }

    private async Task<int> NextSequenceAsync(Guid chatSessionId, CancellationToken ct)
    {
        var hasAny = await _db.ChatMessages.AnyAsync(m => m.ChatSessionId == chatSessionId, ct);
        if (!hasAny) return 0;
        var max = await _db.ChatMessages
            .Where(m => m.ChatSessionId == chatSessionId)
            .MaxAsync(m => m.Sequence, ct);
        return max + 1;
    }

    private static ChatMessageView ToView(ChatMessage m)
        => new(m.Id, m.Role, m.Content, m.Interrupted, m.Sequence, m.CreatedAt);

    private static ChatSessionView ToView(ChatSession session, IReadOnlyList<ChatMessage> messages)
        => new(
            session.Id,
            session.Name,
            session.AiAgentId,
            session.ProviderType,
            AiToolCatalog.ParseAllowlist(session.ToolAllowlistCsv),
            session.CreatedAt,
            messages.Select(ToView).ToList(),
            Permissions: session.Permissions,
            OverrideWorkItemPermissions: session.OverrideWorkItemPermissions);
}
