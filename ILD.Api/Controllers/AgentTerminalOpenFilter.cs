using ILD.Core.Services.Implementations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace ILD.Api.Controllers;

/// <summary>
/// Turns an act refused because the run's agent terminal is open into a 409 whose <c>code</c> tells it apart from a run that
/// has moved on, on every route that can advance a run.
/// </summary>
public sealed class AgentTerminalOpenFilter : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        if (context.Exception is not AgentTerminalOpenException refused) return;
        context.Result = new ConflictObjectResult(new { error = refused.Message, code = AgentTerminalOpenException.Code });
        context.ExceptionHandled = true;
    }
}
