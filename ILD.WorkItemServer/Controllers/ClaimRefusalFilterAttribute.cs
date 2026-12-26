using ILD.WorkItemServer.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace ILD.WorkItemServer.Controllers;

/// <summary>Answers 409 when a write was refused because of who asks: another ILD holds the item, or the caller is too old for claims.</summary>
public sealed class ClaimRefusalFilterAttribute : ExceptionFilterAttribute
{
    public override void OnException(ExceptionContext context)
        => context.Result = context.Exception switch
        {
            WorkItemClaimedException claimed => new ConflictObjectResult(new { error = claimed.Message, claimedBy = claimed.ClaimedBy }),
            IldTooOldException tooOld => new ConflictObjectResult(new { error = tooOld.Message }),
            _ => context.Result,
        };
}
