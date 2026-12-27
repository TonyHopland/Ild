using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace ILD.Api.Controllers;

/// <summary>The name this ILD has on every ILD that shares its board.</summary>
[ApiController]
[Route("api/v1/instance")]
public class InstanceController(
    IInstanceIdentity identity,
    IAppSettingStore settings,
    IWorkItemServerClient client,
    IWorkItemServerOptionsResolver serverOptions,
    ILogger<InstanceController> logger) : ControllerBase
{
    public sealed record SameNamedInstance(string Name, DateTime LastSeenAt);

    public sealed record InstanceResponse(
        string Name, bool NameFromEnvironment, string? Url, IReadOnlyList<SameNamedInstance> SameName, bool HasOthers);

    public sealed record InstanceRequest(string? Name);

    [HttpGet]
    public async Task<InstanceResponse> Get(CancellationToken ct)
    {
        var others = await OthersAsync(ct);
        var sameName = others
            .Where(i => string.Equals(i.Name.Trim(), identity.Name, StringComparison.OrdinalIgnoreCase))
            .Select(i => new SameNamedInstance(i.Name, i.LastSeenAt))
            .ToList();
        return new(identity.Name, identity.NameIsFromEnvironment, identity.Url, sameName, others.Count > 0);
    }

    /// <summary>A blank name goes back to the default.</summary>
    [HttpPut]
    public async Task<IActionResult> Put([FromBody] InstanceRequest request, CancellationToken ct)
    {
        if (identity.NameIsFromEnvironment)
            return Conflict(new { error = $"{InstanceIdentity.NameVariable} sets the name of this ILD, so it cannot be changed here." });
        var name = request.Name?.Trim() ?? "";
        if (name.Length > InstanceIdentity.MaxNameLength)
            return BadRequest(new { error = $"The name may have at most {InstanceIdentity.MaxNameLength} characters." });

        await settings.UpsertAsync(AppSettingKeys.InstanceName, name, ct);
        await identity.RefreshNameAsync(ct);
        return Ok(await Get(ct));
    }

    /// <summary>The other ILDs the server has seen. Only texts hang on it, so a server that does not answer leaves it empty.</summary>
    private async Task<IReadOnlyList<RemoteInstance>> OthersAsync(CancellationToken ct)
    {
        var (instances, _) = await WorkItemServerOutage.TryAsync(logger, "ListInstances",
            async () => await client.ListInstancesAsync(await serverOptions.ResolveForRepositoryAsync(null, ct), ct));
        return (instances ?? []).Where(i => !i.IsYou).ToList();
    }
}
