using System.Globalization;
using System.Text.RegularExpressions;

namespace ILD.Core.Services;

/// <summary>
/// The one readable name of a repository that every ILD instance derives from its own clone URL, such as
/// <c>github.com/owner/repo</c> or <c>dev.azure.com/org/project/repo</c>.
/// </summary>
public static partial class RepositoryAddress
{
    public const int MaxLength = 512;

    private const string AzureHost = "dev.azure.com";
    private const string AzureLegacySuffix = ".visualstudio.com";

    [GeneratedRegex(@"^(?<scheme>[a-z][a-z0-9+.-]*)://", RegexOptions.IgnoreCase)]
    private static partial Regex Scheme();

    [GeneratedRegex(@"^(?<host>\[[^\]]+\]|[^:]+)(:(?<port>\d*))?$")]
    private static partial Regex HostAndPort();

    [GeneratedRegex(@"^(?<user>[^/@]*@)?(?<host>\[[^\]/]+\]|[^\[:/@][^:/@]*):(?<path>.*)$")]
    private static partial Regex HostColonPath();

    // A drive letter, but not a one-letter host with a port.
    [GeneratedRegex(@"^([./~\\]|[a-z]:(?!\d+/))", RegexOptions.IgnoreCase)]
    private static partial Regex LocalPath();

    // "user:password@" before the host. An SSH remote, whose "@" comes before its ":", has none.
    [GeneratedRegex(@"^[^/]*:[^/]+@")]
    private static partial Regex UserAndPassword();

    [GeneratedRegex(@"^\d+(/|$)")]
    private static partial Regex PortNumber();

    /// <summary>The address of <paramref name="urlOrAddress"/>, or null when it names no repository on a host. An address gives itself.</summary>
    public static string? Normalize(string? urlOrAddress)
    {
        var text = (urlOrAddress ?? string.Empty).Trim();
        if (!LocalPath().IsMatch(text)) text = UserAndPassword().Replace(text, "");
        if (text.IndexOfAny(['?', '#']) is >= 0 and var end) text = text[..end];

        if (Locate(text) is not var (host, port, path)
            || host.Any(char.IsWhiteSpace) || Uri.CheckHostName(host) == UriHostNameType.Unknown) return null;

        var segments = Segments(path);
        (host, segments) = AzureDevOps(host, segments) ?? (host, segments);
        if (segments.Count == 0) return null;

        var address = $"{host}{(port is null ? "" : $":{port}")}/{string.Join('/', segments.Select(Escape))}";
        return address.Length > MaxLength || address.Any(char.IsControl) ? null : address;
    }

    private static (string Host, int? Port, string Path)? Locate(string text)
    {
        var scheme = Scheme().Match(text);
        if (!scheme.Success)
        {
            if (LocalPath().IsMatch(text)) return null;
            var remote = HostColonPath().Match(text);
            if (remote.Success && (remote.Groups["user"].Success || !PortNumber().IsMatch(remote.Groups["path"].Value)))
                return (remote.Groups["host"].Value.ToLowerInvariant(), null, remote.Groups["path"].Value);
        }

        var name = scheme.Groups["scheme"].Value.ToLowerInvariant();
        if (name == "file") return null;

        var rest = text[scheme.Length..];
        var slash = rest.IndexOf('/');
        if (slash < 0) return null;
        var authority = rest[..slash];
        var place = HostAndPort().Match(authority[(authority.LastIndexOf('@') + 1)..]);
        if (!place.Success) return null;

        int? port = null;
        if (place.Groups["port"].Value is { Length: > 0 } digits)
        {
            if (!ushort.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var number)) return null;
            port = number == DefaultPort(name) ? null : number;
        }
        return (place.Groups["host"].Value.ToLowerInvariant(), port, rest[slash..]);
    }

    private static int? DefaultPort(string scheme) => scheme switch
    {
        "http" => 80,
        "https" => 443,
        "ssh" => 22,
        _ => null,
    };

    private static List<string> Segments(string path)
    {
        var segments = path.Split('/')
            .Select(s => Uri.UnescapeDataString(s).Trim().ToLowerInvariant())
            .Where(s => s.Length > 0)
            .ToList();
        while (segments.Count > 0 && segments[^1].EndsWith(".git", StringComparison.Ordinal))
        {
            var name = segments[^1][..^4].TrimEnd();
            segments.RemoveAt(segments.Count - 1);
            if (name.Length > 0) segments.Add(name);
        }
        return segments;
    }

    private static (string Host, List<string> Segments)? AzureDevOps(string host, List<string> segments)
    {
        if (host is "ssh.dev.azure.com" or "vs-ssh.visualstudio.com")
            return segments is ["v3", var organization, not "_git" and var project, var repo] ? (AzureHost, [organization, project, repo]) : null;

        List<string> path = segments;
        if (host.EndsWith(AzureLegacySuffix, StringComparison.Ordinal))
            path = [host[..^AzureLegacySuffix.Length], .. segments is ["defaultcollection", ..] ? segments[1..] : segments];
        else if (host != AzureHost)
            return null;

        return path switch
        {
            [var organization, "_git", var repo] => (AzureHost, [organization, repo, repo]),
            [var organization, not "_git" and var project, "_git", var repo] => (AzureHost, [organization, project, repo]),
            _ => null,
        };
    }

    // What would be read differently a second time stays encoded, so that an address gives itself.
    private static string Escape(string segment)
        => segment.Replace("%", "%25").Replace("/", "%2f").Replace("?", "%3f").Replace("#", "%23");
}
