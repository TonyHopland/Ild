namespace ILD.Core.Services.RunHosts;

/// <summary>ILD's own <c>DO_NOT_TRACK</c>, for whatever it starts an agent CLI in. An empty one is left out: some CLIs only check that the variable exists.</summary>
public static class AgentTelemetry
{
    private const string Variable = "DO_NOT_TRACK";

    public static IReadOnlyDictionary<string, string> From(Func<string, string?> setting)
        => setting(Variable) is { } value && !string.IsNullOrWhiteSpace(value)
            ? new Dictionary<string, string> { [Variable] = value }
            : new Dictionary<string, string>();
}
