using ILD.Core.Services.Implementations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace ILD.Api.Controllers;

/// <summary>
/// Turns an act refused because the run's agent terminal is open into a 409 whose <c>code</c> tells it apart from a run that
/// has moved on, on every route that can advance a run. A run being removed is a 409 with no code: it has moved on.
/// </summary>
public sealed class AgentTerminalOpenFilter : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        ConflictObjectResult? refusal = context.Exception switch
        {
            AgentTerminalOpenException open => new(new { error = open.Message, code = AgentTerminalOpenException.Code }),
            RunBeingRemovedException removed => new(new { error = removed.Message }),
            _ => null,
        };
        if (refusal is null) return;
        context.Result = refusal;
        context.ExceptionHandled = true;
    }
}
