using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;

namespace ILD.Core.Services.Implementations;

/// <summary>Turns a config and a runtime into the <see cref="WorktreePreviewResponse"/> every status surface reports.</summary>
internal sealed class PreviewResponses(PreviewProxyBase proxyBase)
{
    public bool ProxyEnabled => proxyBase.Enabled;

    public WorktreePreviewResponse BuildResponse(LoadedPreviewConfig loaded, PreviewRuntime runtime)
    {
        // List every service in the profile — not just the ones with a live process —
        // so the Preview tab can show and individually start services that are stopped.
        // Started services map from their process; the rest report as stopped with the
        // runtime's already-allocated port.
        var profileServices = loaded.Config?.Preview?.Profiles.TryGetValue(runtime.ProfileName, out var profile) == true && profile?.Services != null
            ? WithUnnamedRunning(ServicesOf(profile), runtime)
            : runtime.Processes.Select(p => p.Service).ToList();

        // The bare wi-{id} hostname names one service, so it can only be advertised
        // when the profile has exactly one public service. With more than one, each
        // is advertised under its own wi-{id}-{name} instead — otherwise both would
        // be handed the same URL and one of them would reach the wrong application.
        var singlePublicService = HasSinglePublicService(profileServices);

        var serviceResponses = profileServices.Select(service =>
        {
            var process = runtime.Processes.FirstOrDefault(p => string.Equals(p.Service.Name, service.Name, StringComparison.OrdinalIgnoreCase));
            return process != null
                ? BuildServiceResponse(process, runtime, singlePublicService)
                : BuildStoppedServiceResponse(service, runtime);
        }).ToList();

        foreach (var row in serviceResponses)
            row.DependsOn = PreviewTemplates.DependsOnOf(profileServices.First(s => string.Equals(s.Name, row.Name, StringComparison.OrdinalIgnoreCase)), profileServices);

        return new WorktreePreviewResponse
        {
            Configured = true,
            State = ComputeRuntimeState(serviceResponses),
            WorktreePath = runtime.WorktreePath,
            ConfigPath = loaded.ConfigPath,
            ProfileName = runtime.ProfileName,
            PublicHost = runtime.PublicHost,
            StateDirectory = runtime.StateDirectory,
            Message = loaded.Message,
            Services = serviceResponses,
            Profiles = ProfilesOf(loaded),
        };
    }

    // A running service the file no longer names is listed too, as it was started, so it can be stopped. It comes last, so a
    // port alias the file has since given to another name still leads to that name, and it counts towards who is public,
    // as it does for the proxy.
    private static List<PreviewServiceConfig> WithUnnamedRunning(IReadOnlyList<PreviewServiceConfig> named, PreviewRuntime runtime)
        => [.. named, .. runtime.Processes
            .Where(p => p.IsRunning && !named.Any(s => string.Equals(s.Name, p.Service.Name, StringComparison.OrdinalIgnoreCase)))
            .Select(p => p.Service)];

    internal static bool HasSinglePublicService(IEnumerable<PreviewServiceConfig> services)
        => services.Count(service => service.Public) == 1;

    private WorktreePreviewServiceResponse BuildServiceResponse(ManagedPreviewProcess process, PreviewRuntime runtime, bool singlePublicService)
    {
        var healthUrl = PreviewTemplates.ResolveHealthUrl(process.Service, runtime);
        var port = runtime.Ports.TryGetValue(process.Service.Port, out var allocated) ? allocated : (int?)null;

        var row = new WorktreePreviewServiceResponse
        {
            Name = process.Service.Name,
            PortAlias = process.Service.Port,
            Public = process.Service.Public,
            Status = process.Process.HasExited ? "exited" : "running",
            Port = port,
            SuggestedPort = process.Service.SuggestedPort,
            HealthUrl = healthUrl,
            LocalUrl = PreviewUrls.ComposeLocalUrl(port),
            LogFilePath = process.LogFilePath,
            ProcessId = process.Process.Id,
            ExitCode = process.Process.HasExited ? process.Process.ExitCode : null,
        };
        Address(row, process, runtime, singlePublicService);
        return row;
    }

    /// <summary>
    /// Sets the addresses of a launched service. <c>PublicUrl</c>, what a human is handed, is in strict precedence:
    /// the service's own <c>publicUrl</c> template (an author who spelled out a URL means it); its fixed address while
    /// it has its <c>hostname</c>; the preview proxy origin, which is the only form reachable when ILD runs behind an
    /// ingress that never published the service's port; then the direct <c>http://{publicHost}:{port}</c>. A service
    /// that is not <c>"public": true</c> has one only while it has its name.
    /// <para>
    /// <paramref name="singlePublicService"/> decides whether the bare <c>wi-{id}</c> hostname is this service's to
    /// claim; when it is not, the service is advertised as <c>wi-{id}-{name}</c>. A name that is not a legal DNS label
    /// cannot appear in a hostname at all, so such a service falls back to the direct URL.
    /// </para>
    /// </summary>
    public void Address(WorktreePreviewServiceResponse row, ManagedPreviewProcess process, PreviewRuntime runtime, bool singlePublicService)
    {
        var service = process.Service;
        var claim = process.Hostname;
        row.Hostname = claim?.Name;
        row.HostnameTakenBy = claim?.TakenBy;
        row.HostnameUrl = claim is { IsHeld: true } && !process.Process.HasExited ? proxyBase.BuildUrl(claim.Name) : null;
        row.PublicUrl = service.Public || row.HostnameUrl != null
            ? PreviewUrls.ComposePublicUrl(
                PreviewTemplates.ResolveOptional(service.PublicUrl, runtime, service.Port) ?? row.HostnameUrl,
                proxyBase, runtime.WorkItemId, service.Name, runtime.PublicHost,
                runtime.Ports.TryGetValue(service.Port, out var port) ? port : null, singlePublicService)
            : null;
    }

    // A configured-but-not-running service in an otherwise live runtime. Health and
    // public URLs are left null: their templates can reference other services' ports
    // and resolving them for a service that isn't up adds no value.
    private static WorktreePreviewServiceResponse BuildStoppedServiceResponse(PreviewServiceConfig service, PreviewRuntime runtime)
        => new()
        {
            Name = service.Name,
            PortAlias = service.Port,
            Public = service.Public,
            Status = "stopped",
            Port = service.Port is { } alias && runtime.Ports.TryGetValue(alias, out var port) ? port : null,
            SuggestedPort = service.SuggestedPort,
        };

    private static string ComputeRuntimeState(IReadOnlyList<WorktreePreviewServiceResponse> services)
    {
        if (services.Count == 0)
            return "stopped";
        if (services.Any(s => string.Equals(s.Status, "exited", StringComparison.OrdinalIgnoreCase)))
            return "failed";
        if (services.All(s => string.Equals(s.Status, "running", StringComparison.OrdinalIgnoreCase)))
            return "running";
        if (services.Any(s => string.Equals(s.Status, "running", StringComparison.OrdinalIgnoreCase)))
            return "partial";
        return "stopped";
    }

    public WorktreePreviewResponse BuildStoppedResponse(
        LoadedPreviewConfig loaded,
        string? profileName = null,
        string? publicHost = null,
        string? stateDirectory = null,
        string? configPath = null)
    {
        var resolvedProfileName = profileName ?? (loaded.Configured && loaded.Config != null ? PreviewConfigLoader.SelectProfileName(loaded.Config, null) : null);
        var stoppedServices = resolvedProfileName != null && loaded.Config?.Preview?.Profiles.TryGetValue(resolvedProfileName, out var profile) == true
            ? StoppedRows(profile)
            : new List<WorktreePreviewServiceResponse>();

        return new WorktreePreviewResponse
        {
            Configured = loaded.Configured,
            State = loaded.Configured ? "stopped" : "notConfigured",
            WorktreePath = loaded.WorktreePath,
            ConfigPath = configPath ?? loaded.ConfigPath,
            ProfileName = resolvedProfileName,
            PublicHost = publicHost,
            StateDirectory = stateDirectory,
            Message = loaded.Message,
            Services = stoppedServices,
            Profiles = ProfilesOf(loaded),
        };
    }

    // Status and stop answers read a file as it is, which may hold null where a profile or a service belongs; a start stays strict.
    private static List<PreviewServiceConfig> ServicesOf(PreviewProfileConfig? profile)
        => profile?.Services?.Where(service => service != null).ToList() ?? new();

    private static List<WorktreePreviewServiceResponse> StoppedRows(PreviewProfileConfig? profile)
    {
        var services = ServicesOf(profile);
        return services.Select(service => new WorktreePreviewServiceResponse
        {
            Name = service.Name,
            PortAlias = service.Port,
            Public = service.Public,
            Status = "stopped",
            SuggestedPort = service.SuggestedPort,
            DependsOn = PreviewTemplates.DependsOnOf(service, services),
        }).ToList();
    }

    private static List<WorktreePreviewProfileResponse> ProfilesOf(LoadedPreviewConfig loaded)
        => loaded.Config?.Preview?.Profiles
            .Where(entry => entry.Value != null)
            .Select(entry => new WorktreePreviewProfileResponse { Name = entry.Key, SelfContained = entry.Value.SelfContained, Services = StoppedRows(entry.Value) })
            .ToList() ?? new();

    /// <summary>The snapshot a start begins with: starting, and <paramref name="pending"/> services (all by default) waiting their turn.</summary>
    public WorktreePreviewResponse BuildPendingResponse(LoadedPreviewConfig loaded, string profileName, IReadOnlyCollection<string>? pending = null)
    {
        var response = BuildStoppedResponse(loaded, profileName);
        response.State = "starting";
        foreach (var row in response.Services)
        {
            if (pending == null || pending.Contains(row.Name, StringComparer.OrdinalIgnoreCase))
                row.Status = "pending";
        }

        return response;
    }

    /// <summary>
    /// The final snapshot of a start that failed: what is left once everything it launched
    /// is down. A service that failed keeps its exit code and error; the rest read stopped.
    /// </summary>
    public static void MarkFailed(WorktreePreviewResponse response, Exception failure)
    {
        response.State = "failed";
        response.Message = failure.Message;
        response.Install = null;
        foreach (var row in response.Services)
        {
            row.ProcessId = null;
            if (row.Status == "failed")
                continue;

            row.Status = "stopped";
            row.HealthUrl = null;
            row.PublicUrl = null;
            row.LocalUrl = null;
            row.Hostname = null;
            row.HostnameUrl = null;
            row.HostnameTakenBy = null;
        }
    }
}
