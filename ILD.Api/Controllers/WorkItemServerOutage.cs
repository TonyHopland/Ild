using Microsoft.AspNetCore.Mvc;

namespace ILD.Api.Controllers;

/// <summary>How a read that needs the work item server answers when there is none to ask.</summary>
internal static class WorkItemServerOutage
{
    /// <summary>
    /// Runs <paramref name="read"/>; a missing work item server configuration or an unreachable server becomes a 503
    /// that says so, so the UI reflects the outage rather than a made-up empty answer.
    /// </summary>
    public static async Task<IActionResult> Or503Async(ILogger logger, string operation, Func<Task<IActionResult>> read)
    {
        try
        {
            return await read();
        }
        catch (InvalidOperationException ex)
        {
            // No remote provider configured.
            logger.LogWarning(ex, "{Operation} rejected: {Message}", operation, ex.Message);
            return new ObjectResult(new { error = ex.Message }) { StatusCode = 503 };
        }
        catch (HttpRequestException ex)
        {
            // Remote unreachable. Hard cut: do not silently fall back to
            // the local cache; the UI must reflect the outage.
            logger.LogWarning(ex, "WorkItemServer unreachable for {Operation}", operation);
            return new ObjectResult(new { error = "WorkItemServer unreachable", detail = ex.Message }) { StatusCode = 503 };
        }
    }
}
