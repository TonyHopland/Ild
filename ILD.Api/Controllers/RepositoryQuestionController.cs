using ILD.Core.Services.Implementations;
using ILD.Core.Services.Remote;
using Microsoft.AspNetCore.Mvc;

namespace ILD.Api.Controllers;

/// <summary>Which repository a work item belongs to that names none of this ILD's by address (ADR-0057). Only a person answers, so no agent route does it.</summary>
[ApiController]
[Route("api/v1/workitems/{id}/repository-question")]
public sealed class RepositoryQuestionController(RepositoryConfirmation confirmation, ILogger<RepositoryQuestionController> logger) : ControllerBase
{
    /// <param name="ReplacedAddress">The item's address as the question named it; left out for an item without one.</param>
    public sealed record Answer(Guid RepositoryId, string? ReplacedAddress = null);

    [HttpGet]
    public Task<IActionResult> Ask(string id, CancellationToken cancellationToken)
        => AnswerAsync(nameof(Ask), async () => await confirmation.AskAsync(id, cancellationToken));

    /// <summary>Answers it for every work item the question counted.</summary>
    [HttpPost]
    public async Task<IActionResult> Confirm(string id, [FromBody] Answer answer, CancellationToken cancellationToken)
    {
        if (User?.Identity?.Name is not { Length: > 0 } user)
            return Unauthorized();

        string address;
        try
        {
            address = await confirmation.AddressOfAsync(answer.RepositoryId);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        return await AnswerAsync(nameof(Confirm), async ()
            => await confirmation.ConfirmAsync(id, answer.RepositoryId, address, answer.ReplacedAddress, WorkItemActor.Human(user), cancellationToken) is { } written ? new { written } : null);
    }

    private async Task<IActionResult> AnswerAsync(string operation, Func<Task<object?>> act)
    {
        try
        {
            var (value, outage) = await WorkItemServerOutage.TryAsync(logger, operation, act);
            return outage ?? (value is null ? NotFound() : Ok(value));
        }
        catch (NoRepositoryQuestionException ex)
        {
            return Conflict(new { error = ex.Message });
        }
    }
}
