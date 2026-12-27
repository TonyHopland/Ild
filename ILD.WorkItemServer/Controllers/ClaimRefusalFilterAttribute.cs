using ILD.WorkItemServer.Dtos;
using ILD.WorkItemServer.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace ILD.WorkItemServer.Controllers;

/// <summary>Answers 409 when a claim refuses a write: another ILD holds the item or works on the branch, or the caller is too old for claims.</summary>
public sealed class ClaimRefusalFilterAttribute : ExceptionFilterAttribute
{
    public override void OnException(ExceptionContext context)
        => context.Result = context.Exception switch
        {
            WorkItemClaimedException claimed => new ConflictObjectResult(new { error = claimed.Message, claimedBy = claimed.ClaimedBy }),
            BranchInUseException inUse => new ConflictObjectResult(new { error = inUse.Message, refusal = TransitionResponse.BranchInUse }),
            IldTooOldException tooOld => new ConflictObjectResult(new { error = tooOld.Message }),
            _ => context.Result,
        };
}
