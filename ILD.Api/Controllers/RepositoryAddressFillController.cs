using ILD.Core.Services.Implementations;
using ILD.Core.Services.Remote;
using Microsoft.AspNetCore.Mvc;

namespace ILD.Api.Controllers;

/// <summary>Filling in the repository address, loop name and agent name of work items made before they had them (ADR-0057, ADR-0058). A person's decision, so no agent route does it.</summary>
[ApiController]
[Route("api/v1/repositories/address-fill")]
public sealed class RepositoryAddressFillController(RepositoryAddressFill fill, ILogger<RepositoryAddressFillController> logger) : ControllerBase
{
    /// <summary>What the POST would write; it writes nothing.</summary>
    [HttpGet]
    public Task<IActionResult> Preview(CancellationToken cancellationToken)
        => AnswerAsync(nameof(Preview), async () => await fill.PreviewAsync(cancellationToken));

    [HttpPost]
    public async Task<IActionResult> Write(CancellationToken cancellationToken)
    {
        if (User?.Identity?.Name is not { Length: > 0 } user)
            return Unauthorized();
        return await AnswerAsync(nameof(Write), async () => new { written = await fill.WriteAsync(WorkItemActor.Human(user), cancellationToken) });
    }

    private async Task<IActionResult> AnswerAsync(string operation, Func<Task<object>> act)
    {
        var (value, outage) = await WorkItemServerOutage.TryAsync(logger, operation, act);
        return outage ?? Ok(value);
    }
}
