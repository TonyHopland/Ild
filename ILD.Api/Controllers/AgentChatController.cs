using ILD.Api.Contracts;
using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace ILD.Api.Controllers;

public class AgentChatController : AgentControllerBase
{
    public AgentChatController(
        IWorkItemManager workItems,
        ILoopRunStore runs,
        IAgentSessionResolver sessions,
        IActorPolicy actors)
        : base(workItems, runs, sessions, actors)
    {
    }

    /// <summary>The work items the calling chat follows (ADR-0043).</summary>
    [HttpGet("chat/follows")]
    public async Task<IActionResult> ListChatFollows([FromServices] IChatFollowService follows, CancellationToken cancellationToken)
    {
        var (chatSessionId, error) = await ResolveChatSessionAsync();
        if (error is not null) return error;
        return Ok(new { items = await follows.ListAsync(chatSessionId, cancellationToken) });
    }

    /// <summary>
    /// Follow a work item: the chat is woken, as a turn of its own, when the item changes (ADR-0043 says which changes). Only an item
    /// the chat's scope covers can be followed; the follow ends when the item is done or the scope stops covering it.
    /// </summary>
    [HttpPost("chat/follows")]
    public async Task<IActionResult> FollowWorkItem([FromBody] FollowWorkItemRequest request, [FromServices] IChatFollowService follows, CancellationToken cancellationToken)
    {
        var (chatSessionId, error) = await ResolveChatSessionAsync();
        if (error is not null) return error;
        ChatFollowResult result;
        try
        {
            result = await follows.FollowAsync(chatSessionId, request.WorkItemId ?? string.Empty, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            return WorkItemServerUnreachable(ex);
        }
        return result.Outcome switch
        {
            ChatFollowOutcome.Followed => Ok(new { followed = true }),
            ChatFollowOutcome.ChatNotFound or ChatFollowOutcome.ItemNotFound => NotFound(new { error = result.Error }),
            ChatFollowOutcome.NotCovered => StatusCode(403, new { error = result.Error }),
            _ => Conflict(new { error = result.Error }),
        };
    }

    /// <summary>Stop following a work item.</summary>
    [HttpDelete("chat/follows/{workItemId}")]
    public async Task<IActionResult> UnfollowWorkItem(string workItemId, [FromServices] IChatFollowService follows, CancellationToken cancellationToken)
    {
        var (chatSessionId, error) = await ResolveChatSessionAsync();
        if (error is not null) return error;
        return await follows.UnfollowAsync(chatSessionId, workItemId, cancellationToken)
            ? Ok(new { followed = false })
            : NotFound(new { error = "This chat does not follow that work item." });
    }

    /// <summary>
    /// Clone a repository into the calling chat's <c>repos/</c> folder,
    /// or update the clone made there before, if the chat was started with the
    /// Repositories permission or its schedule allows it. The git
    /// work outlives a cancelled request, so a caller that timed out calls again
    /// and finds it done.
    /// </summary>
    [HttpPost("chat/repositories/{repositoryId}/clone")]
    public async Task<IActionResult> CloneRepositoryIntoChat(
        string repositoryId,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] AgentChatRepositoryCloneRequest? request,
        [FromServices] IChatRepositoryCloner cloner,
        CancellationToken cancellationToken)
    {
        if (Caller.ChatSessionId is not { } chatSessionId)
            return BadRequest(new { error = "A chat-session id is required. Only an agent launched for a chat has one." });

        return ChatRepositoryCloneHttpResult.ToActionResult(
            await cloner.CloneAsync(chatSessionId, repositoryId, request?.Branch, cancellationToken));
    }
}
