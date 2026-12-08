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
    private readonly IWorkItemManager? _workItems;
    private readonly ILogger<ChatService> _log;
    private readonly IChatTitleScheduler? _titles;
    private readonly IChatScheduleNotifier? _schedules;
    private readonly ClaudeProjectFolders _claudeProjects;
    private readonly IEgressPolicy? _egressPolicy;

    private readonly IRunChatFolders _runHost;
    private readonly IAgentTokenService? _agentTokens;
    private readonly ChatPreparations _preparations;
    private readonly IChatFollowService? _follows;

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
        IWorkItemManager? workItems = null,
        ILogger<ChatService>? log = null,
        IChatTitleScheduler? titles = null,
        IChatScheduleNotifier? schedules = null,
        ClaudeProjectFolders? claudeProjects = null,
        IEgressPolicy? egressPolicy = null,
        IAgentTokenService? agentTokens = null,
        ChatPreparations? preparations = null,
        IChatFollowService? follows = null)
    {
        _follows = follows;
        _preparations = preparations ?? new ChatPreparations(notifier);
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
        _claudeProjects = claudeProjects ?? ClaudeProjectFolders.ForProcess();
        _egressPolicy = egressPolicy;
    }

    public async Task<IReadOnlyList<ChatSessionSummaryView>> ListForUserAsync(string userId, CancellationToken ct = default)
    {
        // Lightweight history rows only — no transcripts. Newest activity first so
        // the most recently used chats top the list.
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
                ControlLevel: c.ControlLevel))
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

    public async Task<bool> UpdateSettingsAsync(string userId, Guid sessionId, ChatSettingsUpdate update, CancellationToken ct = default)
    {
        if (update.Level is { } requested && !Enum.IsDefined(requested))
            throw new InvalidOperationException($"Unknown control level {(int)requested}.");
        var add = await ValidControlledIdsAsync(update.AddWorkItemIds);
        var remove = CleanIds(update.RemoveWorkItemIds);

        var session = await _db.ChatSessions.AsNoTracking()
            .Where(c => c.Id == sessionId && c.UserId == userId)
            .Select(c => new { c.ControlLevel, c.AllowCreateWorkItems, c.ToolAllowlistCsv, c.ProviderType })
            .FirstOrDefaultAsync(ct);
        if (session is null) return false;

        string? newTools = null;
        if (update.Tools is not null)
        {
            var normalized = string.Join(',', NormalizeTools(session.ProviderType, update.Tools));
            if (!SameKeys(normalized, session.ToolAllowlistCsv)) newTools = normalized;
        }

        var newLevel = update.Level is { } l && l != session.ControlLevel ? l : (ChatControlLevel?)null;
        var newAllowCreate = update.AllowCreateWorkItems is { } a && a != session.AllowCreateWorkItems ? a : (bool?)null;
        var changes = new List<ChatSettingChange>();
        var at = DateTime.UtcNow;

        // One transaction, so a change is never applied without its transcript line.
        await using var transaction = await _db.Database.BeginTransactionAsync(ct);

        // Written straight to the row, never through a tracked copy, so a turn running
        // now cannot save an older value back over it, and the next check reads the new one.
        if (newLevel is { } level)
        {
            await _db.ChatSessions.Where(c => c.Id == sessionId)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.ControlLevel, level), ct);
            changes.Add(Change("Control level", LevelName(session.ControlLevel), LevelName(level)));
        }
        if (newAllowCreate is { } allowCreate)
        {
            await _db.ChatSessions.Where(c => c.Id == sessionId)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.AllowCreateWorkItems, allowCreate), ct);
            changes.Add(Change("Create work items", AllowedName(session.AllowCreateWorkItems), AllowedName(allowCreate)));
        }
        if (newTools is not null)
        {
            await _db.ChatSessions.Where(c => c.Id == sessionId)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.ToolAllowlistCsv, newTools), ct);
            changes.Add(Change("Tools", ListName(AiToolCatalog.ParseAllowlist(session.ToolAllowlistCsv)), ListName(AiToolCatalog.ParseAllowlist(newTools))));
        }

        if (add.Count > 0 || remove.Count > 0)
        {
            var before = await _db.ChatControlledWorkItems.AsNoTracking()
                .Where(i => i.ChatSessionId == sessionId).OrderBy(i => i.AddedAt).ThenBy(i => i.WorkItemId)
                .Select(i => i.WorkItemId).ToListAsync(ct);
            var toAdd = add.Except(before).Except(remove).ToList();
            var toRemove = remove.Intersect(before).ToList();
            if (toRemove.Count > 0)
                await _db.ChatControlledWorkItems
                    .Where(i => i.ChatSessionId == sessionId && toRemove.Contains(i.WorkItemId))
                    .ExecuteDeleteAsync(ct);
            if (toAdd.Count > 0)
            {
                _db.ChatControlledWorkItems.AddRange(toAdd.Select(wi => new ChatControlledWorkItem
                {
                    Id = Guid.NewGuid(),
                    ChatSessionId = sessionId,
                    WorkItemId = wi,
                    AddedAt = at,
                }));
            }
            if (toAdd.Count > 0 || toRemove.Count > 0)
                changes.Add(Change("Controlled list", ListName(before), ListName(before.Except(toRemove).Concat(toAdd))));
        }

        if (changes.Count == 0) return true;
        _db.ChatSettingChanges.AddRange(changes);
        await _db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        // A lower level, or an item taken off the list, may leave follows the chat can no longer hold (ADR-0043).
        if (_follows is not null && (newLevel is not null || remove.Count > 0))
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

    private static string LevelName(ChatControlLevel level) => level switch
    {
        ChatControlLevel.CreateAndPropose => "Create and propose",
        ChatControlLevel.OwnAndSelected => "Own and selected",
        ChatControlLevel.All => "All",
        _ => level.ToString(),
    };

    private static string AllowedName(bool allowed) => allowed ? "Allowed" : "Not allowed";

    private static string ListName(IEnumerable<string> items)
        => items.ToList() is { Count: > 0 } list ? string.Join(", ", list) : "none";

    private static bool SameKeys(string a, string b)
        => AiToolCatalog.ParseAllowlist(a).ToHashSet(StringComparer.OrdinalIgnoreCase)
            .SetEquals(AiToolCatalog.ParseAllowlist(b));

    /// <summary>The tool keys the provider type supports out of <paramref name="tools"/>; null means its defaults.</summary>
    private List<string> NormalizeTools(string providerType, IReadOnlyList<string>? tools)
    {
        var normalized = AiToolCatalog.NormalizeSelectedToolKeys(_registry.GetTraits(providerType), tools).ToList();
        // Repository access works through the ild tool's MCP server, so it is kept only with it.
        if (tools?.Contains(AiToolCatalog.Repositories, StringComparer.OrdinalIgnoreCase) == true
            && normalized.Contains(AiToolCatalog.Ild, StringComparer.OrdinalIgnoreCase))
            normalized.Add(AiToolCatalog.Repositories);
        return normalized;
    }

    private static List<string> CleanIds(IReadOnlyList<string>? ids)
        => (ids ?? []).Select(i => i?.Trim() ?? string.Empty).Where(i => i.Length > 0).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>
    /// The ids to put on a controlled list: trimmed, without repeats, each naming a work item that exists
    /// (where the work item server can be asked). Throws <see cref="InvalidOperationException"/> for one that does not.
    /// </summary>
    private async Task<List<string>> ValidControlledIdsAsync(IReadOnlyList<string>? ids)
    {
        var clean = CleanIds(ids);
        foreach (var id in clean)
        {
            if (id.Length > ChatControlledWorkItem.MaxWorkItemIdLength || (_workItems is not null && await _workItems.GetWorkItemAsync(id) is null))
                throw new InvalidOperationException($"Work item {id} not found.");
        }
        return clean;
    }

    private Task<IReadOnlyList<ChatControlledItemView>> ItemViewsAsync(IReadOnlyList<string> workItemIds)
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

        var controlled = await _db.ChatControlledWorkItems.AsNoTracking()
            .Where(i => i.ChatSessionId == session.Id)
            .OrderBy(i => i.AddedAt).ThenBy(i => i.WorkItemId)
            .ToListAsync(ct);
        var changes = await _db.ChatSettingChanges.AsNoTracking()
            .Where(c => c.ChatSessionId == session.Id)
            .OrderBy(c => c.At)
            .ToListAsync(ct);

        return ToView(session, messages) with
        {
            ControlledItems = await ItemViewsAsync(controlled.Select(i => i.WorkItemId).ToList()),
            FollowedItems = _follows is null ? [] : await _follows.ListAsync(session.Id, ct),
            SettingChanges = changes.Select(c => new ChatSettingChangeView(c.Id, c.Setting, c.OldValue, c.NewValue, c.At)).ToList(),
        };
    }

    public Task<bool> ExistsForUserAsync(string userId, Guid sessionId, CancellationToken ct = default)
        => _db.ChatSessions.AsNoTracking().AnyAsync(c => c.Id == sessionId && c.UserId == userId, ct);

    public Task<string?> GetOwnerAsync(Guid sessionId, CancellationToken ct = default)
        => _db.ChatSessions.AsNoTracking().Where(c => c.Id == sessionId).Select(c => (string?)c.UserId).FirstOrDefaultAsync(ct);

    public Task<ChatSessionView> StartAsync(string userId, Guid aiProviderId, IReadOnlyList<string>? tools, CancellationToken ct = default)
        => StartAsync(userId, aiProviderId, tools, ChatControlLevel.CreateAndPropose, null, allowCreateWorkItems: true, ct);

    public async Task<ChatSessionView> StartAsync(
        string userId, Guid aiProviderId, IReadOnlyList<string>? tools,
        ChatControlLevel controlLevel, IReadOnlyList<string>? controlledWorkItemIds, bool allowCreateWorkItems, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(controlLevel))
            throw new InvalidOperationException($"Unknown control level {(int)controlLevel}.");
        var controlledIds = await ValidControlledIdsAsync(controlledWorkItemIds);

        var provider = await _providers.GetAiProviderByIdAsync(aiProviderId)
            ?? throw new InvalidOperationException($"AiProvider {aiProviderId} not found");

        // Fail fast if no adapter handles the provider type.
        _ = _registry.ResolveForProvider(provider);

        var normalizedTools = NormalizeTools(provider.Type, tools);

        var id = Guid.NewGuid();
        var scratchPath = _runHost.ChatFolderPath(id, _options.ScratchRoot);

        var session = new ChatSession
        {
            Id = id,
            UserId = userId,
            AiProviderId = provider.Id,
            ProviderType = provider.Type,
            ToolAllowlistCsv = string.Join(',', normalizedTools),
            ControlLevel = controlLevel,
            AllowCreateWorkItems = allowCreateWorkItems,
            ScratchPath = scratchPath,
        };
        _db.ChatSessions.Add(session);
        var addedAt = DateTime.UtcNow;
        _db.ChatControlledWorkItems.AddRange(controlledIds.Select(wi => new ChatControlledWorkItem
        {
            Id = Guid.NewGuid(),
            ChatSessionId = id,
            WorkItemId = wi,
            AddedAt = addedAt,
        }));
        await _db.SaveChangesAsync(ct);

        _preparations.Begin(id, token => _runHost.CreateChatFolderAsync(id, _options.ScratchRoot, token));

        return ToView(session, Array.Empty<ChatMessage>()) with { ControlledItems = await ItemViewsAsync(controlledIds.ToList()) };
    }

    public Task ExecuteTurnAsync(Guid chatSessionId, Guid turnId, string userMessage, CancellationToken ct)
        => ExecuteTurnAsync(chatSessionId, turnId, userMessage, openWorkItemId: null, openLoopDocument: null, ct);

    public Task ExecuteTurnAsync(Guid chatSessionId, Guid turnId, string userMessage, string? openWorkItemId, string? openLoopDocument, CancellationToken ct)
        => ExecuteTurnAsync(chatSessionId, turnId, userMessage, openWorkItemId, openLoopDocument, ChatMessageRole.User, ct);

    public Task ExecuteEventTurnAsync(Guid chatSessionId, Guid turnId, string eventText, CancellationToken ct)
        => ExecuteTurnAsync(chatSessionId, turnId, eventText, openWorkItemId: null, openLoopDocument: null, ChatMessageRole.Event, ct);

    private async Task ExecuteTurnAsync(Guid chatSessionId, Guid turnId, string userMessage, string? openWorkItemId, string? openLoopDocument, string role, CancellationToken ct)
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
        if (await RaiseReadMarkerAsync(session.UserId, chatSessionId, userEntry.Sequence, ct))
            await _notifier.UnreadChangedAsync(session.UserId, chatSessionId);
        await _notifier.MessageAppendedAsync(chatSessionId, turnId, ToView(userEntry));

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
            await FinalizeAssistantAsync(session, turnId, nextSeq + 1, $"[chat-error] {reason}", interrupted: false, newSessionId: null, ct);
            await EndScheduledFiringAsync(session, turnId, reason);
            return;
        }

        if (PredatesContainersException.Applies(_runHost, session.ScratchPath))
        {
            await FinalizeAssistantAsync(session, turnId, nextSeq + 1, $"[chat-error] {PredatesContainersException.Text}", interrupted: false, newSessionId: null, ct);
            await EndScheduledFiringAsync(session, turnId, PredatesContainersException.Text);
            return;
        }

        var provider = await _providers.GetAiProviderByIdAsync(session.AiProviderId);
        if (provider is null)
        {
            await FinalizeAssistantAsync(session, turnId, nextSeq + 1,
                $"[chat-error] AI provider {session.AiProviderId} is no longer configured.", interrupted: false, newSessionId: null, ct);
            await EndScheduledFiringAsync(session, turnId, $"AI provider {session.AiProviderId} is no longer configured.");
            return;
        }

        IAgentAdapter adapter;
        try
        {
            adapter = _registry.ResolveForProvider(provider)();
        }
        catch (Exception ex)
        {
            await FinalizeAssistantAsync(session, turnId, nextSeq + 1,
                $"[chat-error] no adapter for provider type '{provider.Type}': {ex.Message}", interrupted: false, newSessionId: null, ct);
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
            await BuildChatContextAsync(openWorkItemId, loopEditor, tools, session.ScratchPath);

        // Decisions on this chat's edit proposals, global variable suggestions and
        // loop template proposals ride the prompt until a turn that reached the
        // agent acknowledges them below.
        var decidedProposals = await ReadUndeliveredProposalDecisionsAsync(chatSessionId, ct);
        var decidedSuggestions = await ReadUndeliveredSuggestionDecisionsAsync(chatSessionId, ct);
        var decidedLoopProposals = await ReadUndeliveredLoopTemplateDecisionsAsync(chatSessionId, ct);
        var promptForAgent = string.Join("\n\n", new[]
        {
            FormatProposalDecisions(decidedProposals),
            decidedSuggestions.Format(),
            decidedLoopProposals.Format(),
            session.AllowCreateWorkItems ? null : NoCreateWorkItemsNote,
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
            ToolAllowlist: tools,
            SessionId: session.CurrentSessionId,
            IncomingSessionId: session.CurrentSessionId,
            ManageSession: true,
            OnSessionId: sid => capturedSessionId = sid,
            ForkFromSessionId: null,
            ChatSessionId: session.Id,
            AdditionalAllowedDirectories: additionalAllowedDirectories,
            NetworkMode: await _egressPolicy.LaunchModeAsync(ct),
            ChatControlTools: session.ControlLevel >= ChatControlLevel.OwnAndSelected);

        NodeExecutionResult result;
        IssuedAgentToken? agentToken = null;
        try
        {
            agentToken = _agentTokens is null ? null : await _agentTokens.IssueAsync(AgentTokenSource.Chat, session.Id, ct: ct);
            result = await adapter.ExecuteAsync(agentCtx with { AgentApiToken = agentToken?.Token });
        }
        catch (OperationCanceledException)
        {
            result = NodeExecutionResult.Fail("interrupted");
        }
        catch (Exception ex)
        {
            result = NodeExecutionResult.Fail($"[chat-error] {ex.Message}");
        }
        finally
        {
            if (agentToken is not null)
                await _agentTokens!.RevokeAsync(agentToken.TokenId, CancellationToken.None);
        }

        var interrupted = ct.IsCancellationRequested;
        string content;
        if (interrupted)
            content = streamed.ToString();
        else if (result.Success)
            content = string.IsNullOrEmpty(result.Output) ? streamed.ToString() : result.Output!;
        else
            content = !string.IsNullOrWhiteSpace(result.Output) ? result.Output! : $"[chat-error] {result.Error}";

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

        // Same rule for the proposal decisions: acknowledged only once they
        // reached an agent, so a failed launch announces them again next turn.
        if (decidedProposals.Count > 0 && boundThisTurn is not null)
            await MarkProposalDecisionsDeliveredAsync(WorkItemActor.Chat(session.UserId, chatSessionId), decidedProposals);
        if (boundThisTurn is not null)
        {
            await MarkDeliveredAsync(_db.GlobalVariableProposals, decidedSuggestions);
            await MarkDeliveredAsync(_db.LoopTemplateProposals, decidedLoopProposals);
        }

        // An interrupted turn's usage still counts: the provider billed what it ran.
        (TokenUsage, string)? spent = result is { Success: true, Usage: { HasData: true } usage } ? (usage, provider.Name) : null;
        await FinalizeAssistantAsync(session, turnId, nextSeq + 1, content, interrupted, newSessionId, ct, spent);

        // A stopped turn is recorded by whoever started it, which the runner tells.
        if (!interrupted)
            await EndScheduledFiringAsync(session, turnId, result.Success ? null : result.Error ?? "The agent failed.");

        // Whether the turn succeeded is known only here: a failed turn's reply may be
        // stored as the CLI's output, indistinguishable from an answer. Not awaited: a
        // title model never holds up the turn.
        if (_titles is not null && !interrupted && result.Success && await MayTitleAsync(session.Id))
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
        string? openWorkItemId, LoopEditorContext loopEditor, IReadOnlyList<string> tools, string chatScratchPath)
    {
        var hasWorkItem = !string.IsNullOrWhiteSpace(openWorkItemId);
        if (!hasWorkItem && loopEditor == LoopEditorContext.Closed)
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
    /// Told on every turn while the operator has turned off creating work items (ADR-0042),
    /// so the agent proposes instead of trying a create that the server refuses with 403.
    /// </summary>
    private const string NoCreateWorkItemsNote =
        "The operator has not allowed this chat to create work items, so create_workitem will be refused. "
        + "Propose edits to existing work items instead, or ask the operator to allow creating work items in the chat's settings.";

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

    /// <summary>
    /// The decided edit proposals this chat made and has not been told about.
    /// The WorkItem server being down or unconfigured costs the chat nothing but
    /// the notice, which stays owed and is read again next turn.
    /// </summary>
    private async Task<IReadOnlyList<RemoteWorkItemEditProposal>> ReadUndeliveredProposalDecisionsAsync(
        Guid chatSessionId, CancellationToken ct)
    {
        if (_workItems is null) return Array.Empty<RemoteWorkItemEditProposal>();
        try
        {
            return await _workItems.QueryEditProposalsAsync(
                new RemoteEditProposalQuery { CreatedByChatSessionId = chatSessionId, UndeliveredOnly = true }, ct);
        }
        catch (Exception ex) when (IsWorkItemServerUnavailable(ex, ct))
        {
            _log.LogWarning(ex, "Could not read edit proposal decisions for chat {ChatSessionId}", chatSessionId);
            return Array.Empty<RemoteWorkItemEditProposal>();
        }
    }

    /// <summary>
    /// Best effort: an acknowledgement that does not land only means the same
    /// notice is sent once more.
    /// </summary>
    private async Task MarkProposalDecisionsDeliveredAsync(WorkItemActor chat, IReadOnlyList<RemoteWorkItemEditProposal> delivered)
    {
        try
        {
            await _workItems!.MarkEditProposalDecisionsDeliveredAsync(chat,
                delivered.Select(p => p.Id).ToList(), CancellationToken.None);
        }
        catch (Exception ex) when (IsWorkItemServerUnavailable(ex, CancellationToken.None))
        {
            _log.LogWarning(ex, "Could not acknowledge {Count} edit proposal decisions", delivered.Count);
        }
    }

    /// <summary>
    /// An unreachable server, one that refused the call, one that timed out, or
    /// none configured at all — never the turn's own cancellation.
    /// </summary>
    private static bool IsWorkItemServerUnavailable(Exception ex, CancellationToken ct)
        => ex is HttpRequestException or InvalidOperationException
            || (ex is TaskCanceledException && !ct.IsCancellationRequested);

    private static string? FormatProposalDecisions(IReadOnlyList<RemoteWorkItemEditProposal> decided)
    {
        if (decided.Count == 0) return null;
        var lines = new List<string>
        {
            "[Edit proposal decisions]",
            "A human decided these work item edit proposals you made in this chat since you last heard:",
        };
        foreach (var p in decided)
        {
            var outcome = p.Status switch
            {
                RemoteEditProposalStatus.Approved => "Approved; the proposed fields were applied.",
                RemoteEditProposalStatus.Rejected => p.RejectionReason is { } reason
                    ? $"Rejected. Reason: {OneLine(reason)}"
                    : "Rejected, with no reason given.",
                _ => "Stale; the work item changed before it was approved, so nothing was applied. "
                    + "Propose again against its current values if the edit still makes sense.",
            };
            lines.Add($"- Proposal {p.Id} on work item {p.WorkItemId}: {outcome}");
        }
        return string.Join("\n", lines);
    }

    /// <summary>
    /// The decided global variable suggestions this chat made and has not been
    /// told about. A superseded one was replaced by the chat itself, not decided.
    /// </summary>
    private async Task<LocalDecisions> ReadUndeliveredSuggestionDecisionsAsync(Guid chatSessionId, CancellationToken ct)
    {
        var decided = await Undelivered(_db.GlobalVariableProposals, chatSessionId)
            .Where(p => p.Status == GlobalVariableProposalStatus.Approved
                || p.Status == GlobalVariableProposalStatus.Rejected
                || p.Status == GlobalVariableProposalStatus.Stale)
            .OrderBy(p => p.DecidedAt)
            .ToListAsync(ct);
        return new(
            "[Global variable suggestion decisions]",
            "A human decided these global variable suggestions you made in this chat since you last heard:",
            decided.Select(p => new DecisionLine(p.Id, $"- Suggestion {p.Id} for {p.Name}: {OutcomeOf(p)}")).ToList());
    }

    private static string OutcomeOf(GlobalVariableProposal p) => p.Status switch
    {
        GlobalVariableProposalStatus.Approved => "Approved; the variable now holds your suggested text.",
        GlobalVariableProposalStatus.Rejected => RejectedOutcome(p.RejectionReason),
        _ => "Stale; the variable changed before it was approved, so nothing was applied. "
            + "Read it again with get_global_variables and suggest again if the change still makes sense.",
    };

    /// <summary>
    /// The loop template proposals of this chat a human saved or rejected that it
    /// has not been told about. Stale and Superseded are no human's decision: a
    /// proposal can go stale long after the chat ended, and must not bring it back.
    /// </summary>
    private async Task<LocalDecisions> ReadUndeliveredLoopTemplateDecisionsAsync(Guid chatSessionId, CancellationToken ct)
    {
        var decided = await (
                from p in Undelivered(_db.LoopTemplateProposals, chatSessionId)
                where p.Status == LoopTemplateProposalStatus.Applied || p.Status == LoopTemplateProposalStatus.Rejected
                join t in _db.LoopTemplates.AsNoTracking() on p.LoopTemplateId equals t.Id into templates
                from t in templates.DefaultIfEmpty()
                orderby p.DecidedAt
                select new DecidedLoopTemplateProposal(
                    p.Id, t != null ? t.Name : null, p.Status, p.EditedBeforeSave, p.AppliedVersion, p.RejectionReason))
            .ToListAsync(ct);
        return new(
            "[Loop template proposal decisions]",
            "A human decided these loop template changes you proposed in this chat since you last heard:",
            decided.Select(p => new DecisionLine(
                p.Id, $"- Proposal {p.Id} for {p.TemplateName ?? "a template since deleted"}: {OutcomeOf(p)}")).ToList());
    }

    private static string OutcomeOf(DecidedLoopTemplateProposal p) => p.Status switch
    {
        LoopTemplateProposalStatus.Applied when p.EditedBeforeSave =>
            $"Applied as version {p.AppliedVersion}, after the human edited it in the Loop Editor; read it with get_loop_template to see what was saved.",
        LoopTemplateProposalStatus.Applied => $"Applied as version {p.AppliedVersion}, exactly as you proposed it.",
        _ => RejectedOutcome(p.RejectionReason),
    };

    private sealed record DecidedLoopTemplateProposal(
        Guid Id, string? TemplateName, LoopTemplateProposalStatus Status, bool EditedBeforeSave, int? AppliedVersion, string? RejectionReason);

    private static IQueryable<TProposal> Undelivered<TProposal>(DbSet<TProposal> proposals, Guid chatSessionId)
        where TProposal : class, IAgentProposal
        => proposals.AsNoTracking().Where(p => p.CreatedByChatSessionId == chatSessionId && p.DecisionDeliveredAt == null);

    private static string RejectedOutcome(string? reason)
        => reason is { } given ? $"Rejected. Reason: {OneLine(given)}" : "Rejected, with no reason given.";

    private static async Task MarkDeliveredAsync<TProposal>(DbSet<TProposal> proposals, LocalDecisions delivered)
        where TProposal : class, IAgentProposal
    {
        if (delivered.Lines.Count == 0) return;
        var ids = delivered.Lines.Select(l => l.ProposalId).ToList();
        var now = DateTime.UtcNow;
        await proposals
            .Where(p => ids.Contains(p.Id) && p.DecisionDeliveredAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.DecisionDeliveredAt, now), CancellationToken.None);
    }

    /// <summary>
    /// Decisions on this chat's proposals of one kind kept in ILD's own database
    /// (global variable suggestions, loop template proposals; edit proposals live
    /// on the WorkItem server), a line each, as the prompt tells them.
    /// </summary>
    private sealed record LocalDecisions(string Header, string Intro, IReadOnlyList<DecisionLine> Lines)
    {
        public string? Format()
            => Lines.Count == 0 ? null : string.Join("\n", new[] { Header, Intro }.Concat(Lines.Select(l => l.Text)));
    }

    private sealed record DecisionLine(Guid ProposalId, string Text);

    /// <summary>A reason on one line, so each decision stays one line of the notice.</summary>
    private static string OneLine(string text)
        => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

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
        if (_agentTokens is not null)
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
        if (ended > 0 && _schedules is not null)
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
            session.AiProviderId,
            session.ProviderType,
            AiToolCatalog.ParseAllowlist(session.ToolAllowlistCsv),
            session.CreatedAt,
            messages.Select(ToView).ToList(),
            ControlLevel: session.ControlLevel,
            AllowCreateWorkItems: session.AllowCreateWorkItems);
}
