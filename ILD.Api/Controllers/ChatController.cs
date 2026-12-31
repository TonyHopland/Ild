using ILD.Api.Contracts;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace ILD.Api.Controllers;

/// <summary>
/// REST surface for the chat bubble (ADR-0010, retained history ADR-0013). The
/// streaming of a turn happens over the <c>/hubs/chat</c> SignalR hub; these
/// endpoints start chats, list/resume retained history, submit messages (which
/// interrupt any in-flight turn rather than queueing), cancel an in-flight turn
/// on its own, record how far a chat has been read, rename, star and search
/// chats, and delete chats (one or several). Besides an explicit delete, a chat goes only by the
/// opt-in inactivity setting, which spares starred chats (<c>ChatInactivitySweeper</c>).
/// </summary>
[ApiController]
[Route("api/v1/chat")]
public class ChatController : ControllerBase
{
    private readonly IChatService _chat;
    private readonly IChatTurnRunner _runner;
    private readonly ChatPreparations _preparations;

    public ChatController(IChatService chat, IChatTurnRunner runner, ChatPreparations preparations)
    {
        _chat = chat;
        _runner = runner;
        _preparations = preparations;
    }

    [HttpGet("history")]
    public async Task<IActionResult> History(CancellationToken ct)
    {
        if (!TryResolveUser(out var userId, out var error)) return error;
        var chats = await _chat.ListForUserAsync(userId, ct);
        return Ok(chats.Select(c => c with { IsBusy = _runner.ActiveTurnId(c.Id) is not null }));
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        if (!TryResolveUser(out var userId, out var error)) return error;
        var session = await _chat.GetByIdAsync(userId, id, ct);
        if (session is null) return NotFound();

        // Turn liveness lives in the runner, not in the stored session, and a bubble
        // that has just loaded or just reconnected has no other way to learn this
        // chat is mid-turn. Read after the ownership check, so an answer about a
        // turn is only ever given about a chat the caller owns.
        return Ok(session with { ActiveTurnId = _runner.ActiveTurnId(id), Preparing = _preparations.IsPreparing(id), PreparationError = _preparations.FailureOf(id) });
    }

    [HttpPost]
    public async Task<IActionResult> Start([FromBody] StartChatRequest request, CancellationToken ct)
    {
        if (!TryResolveUser(out var userId, out var error)) return error;
        if (!Guid.TryParse(request.AiProviderId, out var providerId))
            return BadRequest(new { error = "A valid aiProviderId is required." });

        try
        {
            var session = await _chat.StartAsync(
                userId, providerId, request.Repositories ?? false, (request.Permissions ?? new ActorPermissionsPatch()).AppliedTo(ActorPermissions.ForNewChat()), request.SelectedWorkItemIds, request.OverrideWorkItemPermissions ?? false, ct);
            return Ok(session with { Preparing = _preparations.IsPreparing(session.Id), PreparationError = _preparations.FailureOf(session.Id) });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { error = ex.Message });
        }
        catch (HttpRequestException ex)
        {
            return WorkItemServerUnreachable(ex);
        }
    }

    [HttpPost("{id:guid}/messages")]
    public async Task<IActionResult> SendMessage(Guid id, [FromBody] ChatMessageRequest request, CancellationToken ct)
    {
        if (!TryResolveUser(out var userId, out var error)) return error;
        if (string.IsNullOrWhiteSpace(request.Content))
            return BadRequest(new { error = "Message content is required." });

        // Authorize against the target chat (scoped by user) before driving it, so a
        // message can only ever reach a chat the caller owns.
        if (!await _chat.ExistsForUserAsync(userId, id, ct))
            return NotFound(new { error = "Chat not found." });

        // Before the runner takes it: a message nothing can answer is not saved.
        if (await _chat.AgentMissingMessageAsync(id, ct) is { } deleted)
            return Conflict(new { error = deleted, code = "agent-missing" });

        // The turn id goes back with the acceptance, so the client that sent the
        // message knows which turn is in flight without waiting to be told over the
        // hub. Read after the ownership check above, like every other answer about a
        // turn here.
        var turnId = await _runner.SubmitAsync(id, request.Content, request.OpenWorkItemId, request.OpenLoopDocument, request.OpenSettingsSection);
        return Accepted(new ChatSendAcceptedView(turnId));
    }

    [HttpPut("{id:guid}/agent")]
    public async Task<IActionResult> ReplaceAgent(Guid id, [FromBody] ReplaceChatAgentRequest request, CancellationToken ct)
    {
        if (!TryResolveUser(out var userId, out var error)) return error;
        try
        {
            return await _chat.ReplaceAgentAsync(userId, id, request.AiAgentId, ct) ? NoContent() : NotFound();
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { error = ex.Message });
        }
    }

    [HttpPost("{id:guid}/interrupt")]
    public async Task<IActionResult> Interrupt(Guid id, CancellationToken ct)
    {
        if (!TryResolveUser(out var userId, out var error)) return error;

        // Confirm ownership before cancelling, so a stop can never reach another
        // user's in-flight turn.
        if (!await _chat.ExistsForUserAsync(userId, id, ct))
            return NotFound();

        // Cancelling is idempotent: with no turn in flight the runner no-ops, so a
        // stop that races the turn finishing is still Accepted.
        await _runner.InterruptAsync(id);
        return Accepted();
    }

    [HttpPost("{id:guid}/read")]
    public async Task<IActionResult> MarkRead(Guid id, [FromBody] MarkChatReadRequest request, CancellationToken ct)
    {
        if (!TryResolveUser(out var userId, out var error)) return error;
        if (request.Sequence is not { } sequence || sequence < 0)
            return BadRequest(new { error = "A non-negative sequence is required." });

        if (!await _chat.ExistsForUserAsync(userId, id, ct))
            return NotFound();

        // A sequence at or below the stored marker is not an error: another tab or
        // a later send may already have read further.
        await _chat.MarkReadAsync(userId, id, sequence, ct);
        return NoContent();
    }

    [HttpPut("{id:guid}/name")]
    public async Task<IActionResult> Rename(Guid id, [FromBody] RenameChatRequest request, CancellationToken ct)
    {
        if (!TryResolveUser(out var userId, out var error)) return error;
        // NUL goes before the length is judged: the rename is a conditional update,
        // which the save-time scrub never sees.
        var name = request.Name is null ? null : ChatTitles.WithoutNul(request.Name).Trim();
        if (string.IsNullOrEmpty(name) || name.Length > RenameChatRequest.MaxNameLength)
            return BadRequest(new { error = $"A name of 1 to {RenameChatRequest.MaxNameLength} characters is required." });

        // Scoped by owner, so another user's chat reads as missing, like an unknown one.
        return await _chat.RenameAsync(userId, id, name, ct) ? NoContent() : NotFound();
    }

    /// <summary>
    /// Change a chat's Repositories permission, permissions, scope or selected list. Operator-only like every route here: the
    /// fallback policy turns an agent token away, so an agent cannot change what its own chat may do (ADR-0050).
    /// </summary>
    [HttpPut("{id:guid}/settings")]
    public async Task<IActionResult> UpdateSettings(Guid id, [FromBody] UpdateChatSettingsRequest request, CancellationToken ct)
    {
        if (!TryResolveUser(out var userId, out var error)) return error;

        try
        {
            var update = new ChatSettingsUpdate(
                request.Permissions, request.Repositories, request.AddWorkItemIds, request.RemoveWorkItemIds, request.OverrideWorkItemPermissions);
            return await _chat.UpdateSettingsAsync(userId, id, update, ct) ? NoContent() : NotFound();
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (HttpRequestException ex)
        {
            return WorkItemServerUnreachable(ex);
        }
    }

    [HttpGet("{id:guid}/permissions")]
    public async Task<IActionResult> GetPermissions(Guid id, CancellationToken ct)
    {
        if (!TryResolveUser(out var userId, out var error)) return error;
        return await _chat.GetPermissionsAsync(userId, id, ct) is { } view ? Ok(view) : NotFound();
    }

    /// <summary>
    /// Make the chat follow a work item (ADR-0043): it is woken when the item changes (ADR-0043 says which changes). Only an
    /// item inside the chat's scope can be followed.
    /// </summary>
    [HttpPost("{id:guid}/follows")]
    public async Task<IActionResult> Follow(Guid id, [FromBody] FollowWorkItemRequest request, [FromServices] IChatFollowService follows, CancellationToken ct)
    {
        if (!TryResolveUser(out var userId, out var error)) return error;
        if (!await _chat.ExistsForUserAsync(userId, id, ct)) return NotFound();
        ChatFollowResult result;
        try
        {
            result = await follows.FollowAsync(id, request.WorkItemId ?? string.Empty, ct);
        }
        catch (HttpRequestException ex)
        {
            return WorkItemServerUnreachable(ex);
        }
        return result.Outcome switch
        {
            ChatFollowOutcome.Followed => NoContent(),
            ChatFollowOutcome.ChatNotFound or ChatFollowOutcome.ItemNotFound => NotFound(new { error = result.Error }),
            _ => Conflict(new { error = result.Error }),
        };
    }

    /// <summary>Every work item the chat created, newest first: what its settings list.</summary>
    [HttpGet("{id:guid}/created-workitems")]
    public async Task<IActionResult> CreatedWorkItems(Guid id, [FromServices] IWorkItemManager workItems, CancellationToken ct)
    {
        if (!TryResolveUser(out var userId, out var error)) return error;
        if (!await _chat.ExistsForUserAsync(userId, id, ct)) return NotFound();
        try
        {
            var created = await workItems.ListSummariesAsync(new WorkItemListQuery
            {
                CreatedByChatSessionId = id,
                OrderBy = WorkItemOrderBy.CreatedAt,
                Take = int.MaxValue,
            });
            return Ok(created.Select(w => new ChatItemView(w.Id, w.Title, w.Status.ToString(), Gone: false)));
        }
        catch (HttpRequestException ex)
        {
            return WorkItemServerUnreachable(ex);
        }
    }

    /// <summary>Stop the chat following a work item, and drop the wake-ups it was not yet told.</summary>
    [HttpDelete("{id:guid}/follows/{workItemId}")]
    public async Task<IActionResult> Unfollow(Guid id, string workItemId, [FromServices] IChatFollowService follows, CancellationToken ct)
    {
        if (!TryResolveUser(out var userId, out var error)) return error;
        if (!await _chat.ExistsForUserAsync(userId, id, ct)) return NotFound();
        return await follows.UnfollowAsync(id, workItemId, ct) ? NoContent() : NotFound();
    }

    [HttpPut("{id:guid}/favorite")]
    public async Task<IActionResult> SetFavorite(Guid id, [FromBody] SetChatFavoriteRequest request, CancellationToken ct)
    {
        if (!TryResolveUser(out var userId, out var error)) return error;
        if (request.Favorite is not { } favorite)
            return BadRequest(new { error = "A boolean favorite is required." });

        // Scoped by owner, so another user's chat reads as missing, like an unknown one.
        return await _chat.SetFavoriteAsync(userId, id, favorite, ct) ? NoContent() : NotFound();
    }

    [HttpGet("search")]
    public async Task<IActionResult> Search([FromQuery] string? q, CancellationToken ct)
    {
        if (!TryResolveUser(out var userId, out var error)) return error;
        // Stored text never holds NUL (the save-time scrub), and the database cannot take it.
        var query = q is null ? null : ChatTitles.WithoutNul(q).Trim();
        if (string.IsNullOrEmpty(query))
            return BadRequest(new { error = "A search query is required." });

        return Ok(await _chat.SearchForUserAsync(userId, query, ct));
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        if (!TryResolveUser(out var userId, out var error)) return error;

        // Confirm ownership before touching the chat, so interrupting an in-flight
        // turn can never act on another user's session.
        if (!await _chat.ExistsForUserAsync(userId, id, ct))
            return NotFound();

        // Deleted while holding the chat's turn gate, so a message sent meanwhile
        // cannot start a turn that recreates what the delete removes.
        await _runner.DeleteAsync(id, () => _chat.DeleteAsync(userId, id, ct));
        return NoContent();
    }

    [HttpPost("delete")]
    public async Task<IActionResult> DeleteMany([FromBody] DeleteChatsRequest? request, CancellationToken ct)
    {
        if (!TryResolveUser(out var userId, out var error)) return error;

        if (request?.Ids is not { Length: > 0 } ids)
            return BadRequest(new { error = "At least one chat id is required." });

        // Only the caller's own chats are listed, so another user's or an unknown id is never
        // touched. Each is deleted while holding its turn gate (see Delete), so neither a
        // streaming reply nor a message sent meanwhile outlives it.
        var wanted = ids.ToHashSet();
        var chats = await _chat.ListForUserAsync(userId, ct);
        foreach (var chat in chats.Where(c => wanted.Contains(c.Id)))
            await _runner.DeleteAsync(chat.Id, () => _chat.DeleteAsync(userId, chat.Id, ct));
        return NoContent();
    }

    private ObjectResult WorkItemServerUnreachable(HttpRequestException ex)
        => StatusCode(503, new { error = "WorkItem Server unreachable", detail = ex.Message });

    private bool TryResolveUser(out string userId, out IActionResult error)
    {
        userId = string.Empty;
        error = Unauthorized();

        // Agents never reach here: chats belong to the user-only surface, so the
        // fallback policy has already turned an agent token away with a 403.
        var username = User.Identity?.Name;
        if (string.IsNullOrEmpty(username))
            return false;

        userId = username;
        return true;
    }
}

public sealed class StartChatRequest
{
    public string AiProviderId { get; set; } = string.Empty;

    /// <summary>Whether the chat may clone repositories (the repositories tool); omitted is off. Every chat gets the read, write, execute and ild tools whatever is sent.</summary>
    public bool? Repositories { get; set; }

    /// <summary>Changes to what a new chat starts with (own scope, acting and creating allowed, everything else ask); omitted starts with that.</summary>
    public ActorPermissionsPatch? Permissions { get; set; }

    /// <summary>The work items to put on the chat's selected list.</summary>
    public string[]? SelectedWorkItemIds { get; set; }

    /// <summary>Whether the chat acts on a work item whose own permission says ask (ADR-0052), from its first message; omitted is off. Chat-only: not part of the permissions patch, so a grant or a schedule cannot take it.</summary>
    public bool? OverrideWorkItemPermissions { get; set; }
}

public sealed class UpdateChatSettingsRequest
{
    /// <summary>The changes to the chat's permissions and scope; omitted leaves them.</summary>
    public ActorPermissionsPatch? Permissions { get; set; }

    /// <summary>Whether the chat may clone repositories; omitted leaves it. Only the repositories tool changes; the chat's other tools stay.</summary>
    public bool? Repositories { get; set; }

    /// <summary>Whether the chat acts on a work item whose own permission says ask (ADR-0052); omitted leaves it. Chat-only: not part of the permissions patch, so a grant cannot take it.</summary>
    public bool? OverrideWorkItemPermissions { get; set; }

    public string[]? AddWorkItemIds { get; set; }

    public string[]? RemoveWorkItemIds { get; set; }
}

public sealed class ReplaceChatAgentRequest
{
    public Guid AiAgentId { get; set; }
}

public sealed class FollowWorkItemRequest
{
    public string? WorkItemId { get; set; }
}

public sealed class DeleteChatsRequest
{
    public Guid[]? Ids { get; set; }
}

public sealed class RenameChatRequest
{
    // The stored name's column length.
    public const int MaxNameLength = 120;

    public string? Name { get; set; }
}

public sealed class SetChatFavoriteRequest
{
    public bool? Favorite { get; set; }
}

public sealed class MarkChatReadRequest
{
    /// <summary>The highest message sequence the user has seen in the chat.</summary>
    public int? Sequence { get; set; }
}

public sealed class ChatMessageRequest
{
    public string Content { get; set; } = string.Empty;

    /// <summary>
    /// The ambient per-turn Chat Context (ADR-0011): the id of the work item the
    /// user has open when sending this message, or null when none is open. A thin
    /// pointer only — the agent pulls the heavy data via tools on demand.
    /// </summary>
    public string? OpenWorkItemId { get; set; }

    /// <summary>The id of the Settings section open when sending this message, or null. Nothing from the page itself.</summary>
    public string? OpenSettingsSection { get; set; }

    /// <summary>
    /// The live <c>ild-loop-template/v2</c> document of the loop open in the Loop
    /// Editor when sending this message, or null when none is open (loop editor
    /// context, ADR-0011). Stashed server-side in the per-session loop scratchpad,
    /// overwritten every message; the agent reads it on demand via
    /// <c>get_current_loop</c>. Carries the diverged, possibly-unsaved client state,
    /// not the persisted version.
    /// </summary>
    public string? OpenLoopDocument { get; set; }
}
