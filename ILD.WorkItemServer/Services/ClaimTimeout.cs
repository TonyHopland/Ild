namespace ILD.WorkItemServer.Services;

/// <summary>How long an ILD may be silent about an item it holds before its claim ends (<c>WorkItemServer:StaleTimeoutMinutes</c>).</summary>
public sealed record ClaimTimeout(TimeSpan Value)
{
    public static readonly ClaimTimeout Default = new(TimeSpan.FromMinutes(15));

    public static ClaimTimeout From(IConfiguration config)
        => config.GetValue<int?>("WorkItemServer:StaleTimeoutMinutes") is { } minutes ? new(TimeSpan.FromMinutes(minutes)) : Default;
}
