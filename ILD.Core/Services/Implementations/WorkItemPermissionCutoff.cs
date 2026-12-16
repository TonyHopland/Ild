using ILD.Core.Services.Interfaces;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Core.Services.Implementations;

/// <summary>
/// The moment the permissions arrived, recorded once. The old <c>AutoMerge</c> and <c>HIL</c> tags are carried over
/// into permissions only for an item created before it; every later item gets its repository's defaults and its tags
/// grant nothing (ADR-0047).
/// </summary>
public sealed class WorkItemPermissionCutoff(IServiceScopeFactory scopes, TimeProvider? clock = null)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTime? _value;

    /// <summary>The recorded cut-off, written now when none is recorded yet.</summary>
    public async Task<DateTime> GetAsync(CancellationToken ct = default)
    {
        if (_value is { } known) return known;
        await _gate.WaitAsync(ct);
        try
        {
            if (_value is { } again) return again;
            using var scope = scopes.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IAppSettingStore>();
            if (await store.GetByKeyAsync(AppSettingKeys.WorkItemPermissionsCarryOverCutoff, ct) is { } stored
                && DateTime.TryParse(stored.Value, null, System.Globalization.DateTimeStyles.RoundtripKind, out var parsed))
                return (_value = parsed.ToUniversalTime()).Value;

            var now = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
            await store.UpsertAsync(AppSettingKeys.WorkItemPermissionsCarryOverCutoff, now.ToString("O"), ct);
            return (_value = now).Value;
        }
        finally { _gate.Release(); }
    }
}
