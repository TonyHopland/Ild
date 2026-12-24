using System.Data;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace ILD.Api.Controllers;

public class AgentVariablesController : AgentControllerBase
{
    public AgentVariablesController(
        IWorkItemManager workItems,
        ILoopRunStore runs,
        IAgentSessionResolver sessions,
        IActorPolicy actors)
        : base(workItems, runs, sessions, actors)
    {
    }

    [HttpGet("variables")]
    public async Task<IActionResult> ListVariables()
    {
        if (Caller.RunId is not { } runId)
            return BadRequest(new { error = "A loop-run id is required. Only an agent launched for a run has one." });

        var variables = await _runs.GetVariablesAsync(runId);
        return Ok(variables.Select(v => new
        {
            name = v.Name,
            value = v.Value,
            updatedAt = v.UpdatedAt ?? v.CreatedAt,
        }));
    }

    [HttpPut("variables/{name}")]
    public async Task<IActionResult> SetVariable(string name, [FromBody] AgentSetVariableRequest request)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        if (Caller.RunId is not { } runId)
            return BadRequest(new { error = "A loop-run id is required. Only an agent launched for a run has one." });

        if (!PromptPlaceholderRegistry.IsValidVariableName(name))
            return BadRequest(new { error = "Variable name must start with a letter and contain only letters, digits, and underscores." });

        if (!await _sessions.RunExistsAsync(runId))
            return NotFound(new { error = $"Loop run not found: {runId}" });

        var value = request.Value ?? string.Empty;
        await _runs.SetVariableAsync(runId, name, value);
        return Ok(new { name, length = value.Length });
    }

    [HttpPost("variables/{name}/append")]
    public async Task<IActionResult> AppendVariable(string name, [FromBody] AgentAppendVariableRequest request)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        if (Caller.RunId is not { } runId)
            return BadRequest(new { error = "A loop-run id is required. Only an agent launched for a run has one." });

        if (!PromptPlaceholderRegistry.IsValidVariableName(name))
            return BadRequest(new { error = "Variable name must start with a letter and contain only letters, digits, and underscores." });

        if (!await _sessions.RunExistsAsync(runId))
            return NotFound(new { error = $"Loop run not found: {runId}" });

        var length = await _runs.AppendVariableAsync(runId, name, request.Text ?? string.Empty);
        return Ok(new { name, length });
    }

    // -- Global variables (ADR-0027, ADR-0048, ADR-0051) -----------------------
    //
    // Agents read the global variables and ask for a whole new value for one. It is always a request a person approves or rejects on
    // RequestsController, from a run, a chat or a grant, whatever the actor's switches say.

    [HttpGet("global-variables")]
    public async Task<IActionResult> ListGlobalVariables(
        [FromServices] IGlobalVariableStore globals, CancellationToken cancellationToken)
        => Ok((await globals.GetAllAsync(cancellationToken)).Select(v => new
        {
            name = v.Name,
            value = v.Value,
            updatedAt = v.UpdatedAt,
        }));

    [HttpPut("global-variables/{name}")]
    public async Task<IActionResult> SetGlobalVariable(
        string name,
        [FromBody] AgentGlobalVariableRequest request,
        [FromServices] IGlobalVariableRequestService requests,
        CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);
        request.Name = name;

        var (proposer, sessionError) = await ResolveRequestingSessionAsync();
        if (sessionError is not null)
            return sessionError;

        var result = await requests.AskAsync(request, proposer!, cancellationToken);
        return result.Outcome switch
        {
            GlobalVariableRequestOutcome.Created => StatusCode(StatusCodes.Status202Accepted, CreatedRequest(result.Request!)),
            GlobalVariableRequestOutcome.TooManyPending => Conflict(new { error = Data.Entities.Request.MaxWorkItemRequests + " requests are already waiting; wait for them to be decided." }),
            _ => BadRequest(new { error = result.Error }),
        };
    }
}
