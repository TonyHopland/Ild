using Xunit;

namespace ILD.Tests;

/// <summary>
/// Preview-service tests that start services on loopback ports. A port is picked
/// by finding one free and binding it afterwards, so two of these starting at
/// once could be handed the same port; they run one at a time among themselves,
/// in parallel with the rest of the suite. The rest of the suite binds ports too,
/// so a service that must get its port suggests one with <see cref="SuggestedPort"/>.
/// </summary>
[CollectionDefinition(Name)]
public sealed class PreviewPortsCollection
{
    public const string Name = "PreviewPorts";

    /// <summary>
    /// A port for a test service's <c>suggestedPort</c>, below the range the system hands out on its own
    /// (32768 and up on Linux, 49152 and up elsewhere). One of those can be given to any other socket between
    /// the preview finding it free and the service binding it, and the service then exits with EADDRINUSE.
    /// </summary>
    public static int SuggestedPort() => Random.Shared.Next(20_000, 32_000);
}
