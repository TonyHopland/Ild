namespace ILD.Data.DTOs;

/// <summary>
/// Whether an adapter's CLI accepts a model selector, and what a blank
/// <see cref="Entities.AiProvider.Model"/> means for it. Declared by the adapter
/// rather than inferred from the provider type, so the UI and the adapter's
/// launch check both read one answer instead of keeping their own list of types.
/// </summary>
public enum AdapterModelSupport
{
    /// <summary>The CLI's model flag has not been verified for this adapter: no field, no flag.</summary>
    Unsupported,

    /// <summary>Blank is meaningful and means "whatever the CLI picks by default"; the flag is then omitted entirely.</summary>
    Optional,

    /// <summary>
    /// The model is part of the provider's connection details. It may be saved blank, to be picked in the CLI
    /// (ADR-0056); until there is one, a launch is refused.
    /// </summary>
    Required,
}

/// <summary>
/// One registered provider type as the AI Providers form sees it, before any
/// provider of that type exists. <paramref name="CliAuth"/> is null for a type
/// that connects with a Base URL and API key. <paramref name="CanSignIn"/> says ILD keeps a login made in its CLI,
/// which a type that takes a Base URL may offer too.
/// </summary>
public record AgentAdapterDescriptor(
    string Type, AdapterModelSupport ModelSupport, string DisplayName, CliAuthTraits? CliAuth, bool CanSignIn);
