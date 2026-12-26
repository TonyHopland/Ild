using ILD.WorkItemServer.Dtos;
using ILD.WorkItemServer.Services;
using Microsoft.AspNetCore.Mvc;

namespace ILD.WorkItemServer.Controllers;

/// <summary>The ILDs that share this board, by name.</summary>
[ApiController]
[Route("instances")]
public sealed class InstancesController(IWorkItemService svc) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<InstanceDto>>> List(CancellationToken ct) => Ok(await svc.GetInstancesAsync(ct));
}
