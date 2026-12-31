namespace ILD.Core.Services.RunHosts;

/// <summary>
/// Where runs execute, which is not a setting: ILD started from its own image runs them in containers, or in pods when
/// that image runs in a Kubernetes cluster; ILD started any other way (<c>dotnet run</c>, as a developer or a preview of
/// ILD does) runs them as its own processes.
/// </summary>
public static class RunHostOptions
{
    /// <summary>Set by ILD's image, and only there: ILD runs from that image.</summary>
    public const string ImageMarker = "ILD_IMAGE";

    /// <summary>Set by Kubernetes in every container of a pod.</summary>
    public const string KubernetesMarker = "KUBERNETES_SERVICE_HOST";

    /// <summary>What a run's pod or container may use, for both hosts that isolate runs; the older <c>ILD_K8S_*</c> names still work for kubernetes.</summary>
    public const string CpuLimitSetting = "ILD_RUN_CPU_LIMIT";

    /// <summary>The most processes a run's container may hold, so a fork bomb stops at it; <c>0</c> means no limit. Containers only: a pod's limit is the kubelet's.</summary>
    public const string PidsLimitSetting = "ILD_RUN_PIDS_LIMIT";

    public const string MemoryLimitSetting = "ILD_RUN_MEMORY_LIMIT";

    /// <summary>
    /// Whether runs get their toolchains and agents from the shared store (<c>on</c>, the default) or only what the
    /// runner image has (<c>off</c>, for a full runner image).
    /// </summary>
    public const string ToolchainsSetting = "ILD_RUN_TOOLCHAINS";

    /// <summary>How often a loose toolchain spec in the store is asked what it resolves to now: <c>1d</c>, <c>12h</c>, <c>30m</c>, or <c>off</c>.</summary>
    public const string ToolchainsRefreshSetting = "ILD_RUN_TOOLCHAINS_REFRESH";

    /// <summary>The days a toolchain, repository folder or repository zone may go unasked for before the store removes it (agent versions not asked for in 2 days go regardless): a whole number, or <c>off</c> for no pruning at all.</summary>
    public const string ToolchainsUnusedSetting = "ILD_RUN_TOOLCHAINS_UNUSED_DAYS";

    /// <summary>Days a version must have been published before a refresh moves a loose spec to it: a whole number, <c>0</c> for no wait. A first install is not held back.</summary>
    public const string ToolchainsMinReleaseAgeSetting = "ILD_RUN_TOOLCHAINS_MIN_RELEASE_AGE";

    public const int DefaultToolchainsMinReleaseAgeDays = 7;

    public const int DefaultToolchainsUnusedDays = 14;

    /// <summary><see cref="ToolchainsMinReleaseAgeSetting"/>: 7 days when unset.</summary>
    /// <exception cref="InvalidOperationException">The value is not a whole number of days from 0 to 365.</exception>
    public static int ToolchainsMinReleaseAgeOf(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return DefaultToolchainsMinReleaseAgeDays;
        return int.TryParse(value.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var days) && days <= 365
            ? days
            : throw new InvalidOperationException($"{ToolchainsMinReleaseAgeSetting} is '{value}'; it must be a whole number of days from 0 to 365 (0 for no wait).");
    }

    private static readonly TimeSpan MaxToolchainsSpan = TimeSpan.FromDays(3650);

    /// <summary><see cref="ToolchainsRefreshSetting"/>: a day when unset, null when off.</summary>
    /// <exception cref="InvalidOperationException">The value is not a number of days, hours or minutes, or off.</exception>
    public static TimeSpan? ToolchainsRefreshOf(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return TimeSpan.FromDays(1);
        var text = value.Trim().ToLowerInvariant();
        if (text == "off") return null;
        if (text.Length > 1 && int.TryParse(text[..^1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var count) && count is > 0 and <= 5_256_000)
        {
            var span = text[^1] switch { 'd' => TimeSpan.FromDays(count), 'h' => TimeSpan.FromHours(count), 'm' => TimeSpan.FromMinutes(count), _ => TimeSpan.Zero };
            if (span > TimeSpan.Zero && span <= MaxToolchainsSpan) return span;
        }
        throw new InvalidOperationException($"{ToolchainsRefreshSetting} is '{value}'; it must be a number of days, hours or minutes such as 1d, 12h or 30m, no more than 10 years, or off.");
    }

    /// <summary><see cref="ToolchainsUnusedSetting"/>: 14 days when unset, null when off.</summary>
    /// <exception cref="InvalidOperationException">The value is not a whole number of days, 1 or more, or off.</exception>
    public static TimeSpan? ToolchainsUnusedOf(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return TimeSpan.FromDays(DefaultToolchainsUnusedDays);
        var text = value.Trim().ToLowerInvariant();
        if (text == "off") return null;
        return int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var days) && days is > 0 and <= 3650
            ? TimeSpan.FromDays(days)
            : throw new InvalidOperationException($"{ToolchainsUnusedSetting} is '{value}'; it must be a whole number of days, from 1 to 3650, or off.");
    }

    /// <summary>Minutes the shared chat container or pod may sit idle before it is removed; <c>0</c> turns the removal off.</summary>
    public const string ChatIdleTimeoutSetting = "ILD_CHAT_IDLE_TIMEOUT_MINUTES";

    /// <summary><see cref="ChatIdleTimeoutSetting"/>: 30 minutes when unset, <see cref="TimeSpan.Zero"/> when off.</summary>
    /// <exception cref="InvalidOperationException">The value is not a whole number of minutes, 0 or more.</exception>
    public static TimeSpan ChatIdleTimeoutOf(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return TimeSpan.FromMinutes(30);
        return int.TryParse(value.Trim(), out var minutes) && minutes >= 0
            ? TimeSpan.FromMinutes(minutes)
            : throw new InvalidOperationException($"{ChatIdleTimeoutSetting} is '{value}'; it must be a whole number of minutes, or 0 to never remove the chat container.");
    }

    /// <summary><see cref="ToolchainsSetting"/>: on when unset.</summary>
    /// <exception cref="InvalidOperationException">The value is neither on nor off.</exception>
    public static bool ToolchainsOn(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return true;
        return value.Trim().ToLowerInvariant() switch
        {
            "on" or "true" or "1" => true,
            "off" or "false" or "0" => false,
            _ => throw new InvalidOperationException($"{ToolchainsSetting} is '{value}'; it must be on or off."),
        };
    }

    /// <summary>The host for an ILD whose environment <paramref name="environment"/> reads.</summary>
    public static RunHostKind Detect(Func<string, string?> environment)
    {
        if (string.IsNullOrWhiteSpace(environment(ImageMarker))) return RunHostKind.Local;
        return string.IsNullOrWhiteSpace(environment(KubernetesMarker)) ? RunHostKind.Container : RunHostKind.Kubernetes;
    }
}
