using System.Text.RegularExpressions;
using ILD.Data.Entities;

namespace ILD.Core.Services.Implementations.ModelGateway;

/// <summary>
/// The one sentence that says a provider holds no login ILD can use, and what to do about it. The adapter ends a turn with it
/// before an agent starts, and the gateway answers a call with it when the login went while the agent ran (ADR-0031).
/// It names the provider and the way out, and never carries any part of a credential.
/// </summary>
public static partial class ProviderSignIn
{
    /// <summary>The status the gateway answers with. The agent CLIs treat 403 as final: they do not retry it and do not tell the person to run <c>/login</c>.</summary>
    public const int GatewayStatus = 403;

    public static string NotSignedInMessage(AiProvider provider)
    {
        var name = string.IsNullOrWhiteSpace(provider.Name) ? "This provider" : provider.Name.Trim();
        var wayOut = GatewayRoutes.RouteFor(provider.Type) switch
        {
            GatewayRoutes.Anthropic or GatewayRoutes.ChatGpt or GatewayRoutes.GitHub => "Use its Sign in button under Settings → AI Providers.",
            _ => "Add its API key under Settings → AI Providers.",
        };
        return $"{name} isn't signed in. {wayOut}";
    }

    /// <summary>The message for a provider the gateway can no longer find.</summary>
    public const string UnknownProviderMessage = "ILD holds no login for this provider. Sign in under Settings → AI Providers.";

    /// <summary>Whether <paramref name="text"/> carries a message of <see cref="NotSignedInMessage"/>, in the agent's error or a result's.</summary>
    public static bool IsNotSignedIn(string? text)
        => !string.IsNullOrEmpty(text) && SignInMarker().IsMatch(text);

    /// <summary>
    /// The part of the message every provider shares, for what reads the message back (the failure classifier). It ends before
    /// the arrow, which a CLI that echoes the gateway's JSON answer shows escaped.
    /// </summary>
    public const string MarkerPattern = @"isn't signed in\. (?:Use its Sign in button|Add its API key) under Settings";

    [GeneratedRegex(MarkerPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex SignInMarker();
}
