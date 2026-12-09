using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Data.Stores;
using Microsoft.AspNetCore.Mvc;

namespace ILD.Api.Controllers;

/// <summary>The one mapping to HTTP of a control act's outcome, for the operator's routes and the agent surface alike.</summary>
public static class RunControlHttpResult
{
    /// <summary>The response for an act that was not done; null when it was.</summary>
    public static IActionResult? ToRefusal(this RunControlOutcome outcome) => outcome.Result switch
    {
        RunControlResult.Done => null,
        RunControlResult.WorkItemNotFound => new NotFoundResult(),
        RunControlResult.Invalid => new BadRequestObjectResult(new { error = outcome.Error }),
        _ => new ConflictObjectResult(new { error = outcome.Error }),
    };

    /// <summary>
    /// Deliver an answer to the run it names. Delivery re-launches the run loop itself; a stale or closed run is a 409.
    /// </summary>
    public static async Task<IActionResult> AnswerAsync(Guid? runId, Func<Guid, Task<bool>> deliver)
    {
        if (runId is not { } run || run == Guid.Empty)
            return new BadRequestObjectResult(new { error = "The answer must name the run it answers (runId)." });

        bool ok;
        try { ok = await deliver(run); }
        catch (RunClosedException ex) { return new ConflictObjectResult(new { error = ex.Message }); }
        catch (HumanFeedbackRefusedException ex) { return new ConflictObjectResult(new { error = ex.Message }); }
        return ok ? new OkResult() : new NotFoundResult();
    }
}
