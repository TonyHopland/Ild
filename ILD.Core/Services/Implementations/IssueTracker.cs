using System.Text.Json;
using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ILD.Core.Services.Implementations;

public sealed class IssueTracker : IIssueTracker
{
    private const string ProviderFailed = "The provider request failed.";
    private const int MaxUrlLength = 2048;
    private const string PersonCan = "A person can link the issue on the work item, or set the repository's \"Issues\".";

    private readonly IProviderStore _providers;
    private readonly IReadOnlyList<IRemoteGitProviderAdapter> _adapters;
    private readonly HttpClient _http;
    private readonly ILogger<IssueTracker> _log;

    public IssueTracker(
        IProviderStore providers, IEnumerable<IRemoteGitProviderAdapter> adapters, HttpClient http, ILogger<IssueTracker>? log = null)
    {
        _providers = providers;
        _adapters = adapters.ToArray();
        _http = http;
        _log = log ?? NullLogger<IssueTracker>.Instance;
    }

    public async Task<IssueUrlCheck> CheckUrlAsync(Guid? repositoryId, string url, IssueReach reach, CancellationToken ct = default)
    {
        url = url.Trim();
        if (TryWebAddress(url, out var address) && address.UserInfo.Length > 0)
            return new(null, "The address cannot contain a user name or password.");
        var (target, refusal) = await ResolveAsync(repositoryId, url, reach);
        if (refusal is not null) return new(null, refusal);
        if (target is null)
        {
            if (reach != IssueReach.Any) return new(null, await RefusedAsync(repositoryId, url), Covered: false);
            return UnusableAddress(url) is { } unusable ? new(null, unusable, Covered: false) : new(url, null, Covered: false);
        }

        var (problem, answered) = await GuardedAsync<(string?, bool)>(
            async () => (await target.Adapter.CheckIssueAsync(_http, target.Provider, target.Issue, ct), true),
            (ProviderFailed, false), $"Checking issue {url}", ct);
        return problem is not null ? new(null, problem, !answered) : new(target.Issue.WebUrl, null);
    }

    public async Task<RemoteIssueResult<RemoteIssue>> GetAsync(
        Guid? repositoryId, string issueUrl, IssueReach reach, Guid? runRepositoryId = null, CancellationToken ct = default)
    {
        var (target, refusal) = await ResolveAsync(repositoryId, issueUrl, reach);
        if (target is null)
            return RemoteIssueResult<RemoteIssue>.Failure(
                refusal ?? (reach == IssueReach.Any ? NoProvider(issueUrl) : await RefusedAsync(repositoryId, issueUrl)));
        if (runRepositoryId is { } own && !await UsesAsync(own, target.Provider, mine => Covers(mine, issueUrl)))
            return RemoteIssueResult<RemoteIssue>.Failure(NotTheRuns(target.Provider));
        return await GuardedAsync(
            () => target.Adapter.GetIssueAsync(_http, target.Provider, target.Issue, ct),
            RemoteIssueResult<RemoteIssue>.Failure(ProviderFailed), $"Reading issue {issueUrl}", ct);
    }

    public async Task<RemoteIssueResult<RemoteIssuePage>> ListAsync(
        Guid repositoryId, string? scope, RemoteIssueQuery query, Guid? runRepositoryId = null, CancellationToken ct = default)
    {
        if (await _providers.GetRepositoryByIdAsync(repositoryId) is not { } repository)
            return RemoteIssueResult<RemoteIssuePage>.Failure("No such repository.");
        var (issues, code) = await OwnProvidersAsync(repository);
        if ((repository.IssueProviderId is null ? code : issues) is not { } tracker)
            return RemoteIssueResult<RemoteIssuePage>.Failure("No remote provider is configured for this repository's issues.");
        if (runRepositoryId is { } own && !await UsesAsync(own, tracker.Provider, mine =>
                !tracker.Adapter.HasOrganizations || mine.Home.Owner.Equals(tracker.Home.Owner, StringComparison.OrdinalIgnoreCase)))
            return RemoteIssueResult<RemoteIssuePage>.Failure(NotTheRuns(tracker.Provider));
        if (tracker.Adapter.TryResolveIssueScope(tracker.Home, scope) is not { } listed)
            return RemoteIssueResult<RemoteIssuePage>.Failure(
                $"'{scope}' is not a tracker on {tracker.Provider.Name}, the issue provider of {repository.Name}. Name another repository as owner/repo, or on Azure DevOps a project of the same organisation.");
        return await GuardedAsync(
            () => tracker.Adapter.ListIssuesAsync(_http, tracker.Provider, listed, query, ct),
            RemoteIssueResult<RemoteIssuePage>.Failure(ProviderFailed), $"Listing issues for repository {repositoryId}", ct);
    }

    public async Task<RemoteIssueCommentResult> CommentAsync(Guid? repositoryId, string issueUrl, string body, CancellationToken ct = default)
    {
        var (target, refusal) = await ResolveAsync(repositoryId, issueUrl, IssueReach.Any);
        if (target is null) return new RemoteIssueCommentResult(false, null, refusal ?? NoProvider(issueUrl));
        return await GuardedAsync(async () =>
        {
            if (await target.Adapter.CheckIssueAsync(_http, target.Provider, target.Issue, ct) is { } problem)
                return new RemoteIssueCommentResult(false, null, problem);
            return await target.Adapter.CreateIssueCommentAsync(_http, target.Provider, target.Issue, body, ct);
        }, new RemoteIssueCommentResult(false, null, ProviderFailed), $"Commenting on issue {issueUrl}", ct);
    }

    public async Task<string?> UnreachableReasonAsync(Guid? repositoryId, string issueUrl)
    {
        var (target, refusal) = await ResolveAsync(repositoryId, issueUrl, IssueReach.Any);
        return target is not null ? null : refusal ?? NoProvider(issueUrl);
    }

    public async Task<IssuePlaceholders?> DescribeAsync(Guid? repositoryId, string? issueUrl)
    {
        if (string.IsNullOrWhiteSpace(issueUrl)) return null;
        var url = issueUrl.Trim();
        var (target, _) = await ResolveAsync(repositoryId, url, IssueReach.Any);
        if (target is null) return new IssuePlaceholders(url, "", url);

        var issue = target.Issue;
        // The short form means something only on the code's own provider; anywhere else it would name an unrelated issue.
        var code = repositoryId is { } id && await _providers.GetRepositoryByIdAsync(id) is { } repository
            ? (await OwnProvidersAsync(repository)).Code
            : null;
        if (code is null || !Covers(code, url))
            return new IssuePlaceholders(issue.WebUrl, issue.Number, issue.WebUrl);

        // An Azure DevOps work item is mentioned by its id alone, whichever project it is in.
        var plain = code.Adapter.HasOrganizations
            || (issue.Owner.Equals(code.Home.Owner, StringComparison.OrdinalIgnoreCase)
                && issue.Repo.Equals(code.Home.Project, StringComparison.OrdinalIgnoreCase));
        return new IssuePlaceholders(issue.WebUrl, issue.Number, plain ? $"#{issue.Number}" : $"{issue.Owner}/{issue.Repo}#{issue.Number}");
    }

    public async Task<string?> CheckProjectAsync(Guid providerId, string project)
    {
        if (await _providers.GetRemoteProviderByIdAsync(providerId) is not { } provider)
            return "No such issue provider.";
        if (AdapterOf(provider) is not { } adapter)
            return $"{provider.Name} has no issues ILD can read.";
        if (adapter.TryParseIssueProject(provider, project) is not null) return null;
        return adapter.HasOrganizations
            ? $"Name the project on {provider.Name} as organisation/project."
            : $"Name the project on {provider.Name} as owner/repo.";
    }

    /// <summary>A provider that cannot be reached or answers with something unreadable is an answer for the agent, not a fault.</summary>
    private async Task<T> GuardedAsync<T>(Func<Task<T>> call, T failed, string what, CancellationToken ct)
    {
        try
        {
            return await call();
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "{What} failed", what);
            return failed;
        }
    }

    private sealed record Target(RemoteIssueRef Issue, RemoteProvider Provider, IRemoteGitProviderAdapter Adapter);

    /// <summary>A provider a repository names, and the project on it that the repository's login is for.</summary>
    private sealed record Own(RemoteProvider Provider, IRemoteGitProviderAdapter Adapter, IssueHome Home);

    private IRemoteGitProviderAdapter? AdapterOf(RemoteProvider provider)
        => _adapters.FirstOrDefault(a => a.ProviderType.Equals(provider.Type, StringComparison.OrdinalIgnoreCase));

    private async Task<(Own? Issues, Own? Code)> OwnProvidersAsync(Repository repository)
    {
        Own? issues = null, code = null;
        if (repository.IssueProviderId is { } issueProviderId
            && await _providers.GetRemoteProviderByIdAsync(issueProviderId) is { } issueProvider
            && AdapterOf(issueProvider) is { } issueAdapter
            && issueAdapter.TryParseIssueProject(issueProvider, repository.IssueProject ?? string.Empty) is { } issueHome)
            issues = new(issueProvider, issueAdapter, issueHome);
        if (await _providers.GetRemoteProviderByIdAsync(repository.RemoteProviderId) is { } codeProvider
            && AdapterOf(codeProvider) is { } codeAdapter
            && Uri.TryCreate(repository.CloneUrl, UriKind.Absolute, out var cloneUri)
            && codeAdapter.TryResolve(codeProvider, cloneUri) is { } resolved)
            code = new(codeProvider, codeAdapter, codeAdapter.IssueHomeOf(resolved));
        return (issues, code);
    }

    private static bool TryWebAddress(string url, out Uri uri)
        => Uri.TryCreate(url.Trim(), UriKind.Absolute, out uri!) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static bool Covers(Own own, string url)
        => TryWebAddress(url, out var uri) && own.Adapter.Covers(own.Provider, uri, own.Home.Owner);

    /// <summary>
    /// The issue an address names through the first provider that covers it: the repository's issue provider, then its code provider,
    /// then, for <see cref="IssueReach.Any"/>, the others by name. Neither a target nor a refusal when no provider covers it, and a
    /// refusal when the one that does has no issue there: another login is never tried instead.
    /// </summary>
    private async Task<(Target? Target, string? Refusal)> ResolveAsync(Guid? repositoryId, string url, IssueReach reach)
    {
        Repository? repository = null;
        if (repositoryId is { } id && id != Guid.Empty && (repository = await _providers.GetRepositoryByIdAsync(id)) is null && reach != IssueReach.Any)
            return (null, "The work item's repository no longer exists.");
        if (!TryWebAddress(url, out var uri)) return (null, null);

        var candidates = new List<(RemoteProvider Provider, IRemoteGitProviderAdapter Adapter, string? Organization)>();
        if (repository is not null)
        {
            var (issues, code) = await OwnProvidersAsync(repository);
            foreach (var (providerId, own) in new[] { (repository.IssueProviderId, issues), ((Guid?)repository.RemoteProviderId, code) })
            {
                if (own is not null) candidates.Add((own.Provider, own.Adapter, own.Home.Owner));
                // A person's link keeps the repository's order even where no project, and so no organisation, can be worked out.
                else if (reach == IssueReach.Any && providerId is { } named
                    && await _providers.GetRemoteProviderByIdAsync(named) is { } provider && AdapterOf(provider) is { } adapter)
                    candidates.Add((provider, adapter, null));
            }
        }
        if (reach == IssueReach.Any)
        {
            // A repository's provider that was tried above is not tried again without the repository's organisation.
            var tried = candidates.Select(c => c.Provider.Id).ToHashSet();
            foreach (var other in (await _providers.GetAllRemoteProvidersAsync())
                         .Where(p => !tried.Contains(p.Id))
                         .OrderBy(p => p.Name, StringComparer.Ordinal).ThenBy(p => p.Id))
                if (AdapterOf(other) is { } adapter) candidates.Add((other, adapter, null));
        }

        foreach (var (provider, adapter, organization) in candidates)
        {
            if (!adapter.Covers(provider, uri, organization)) continue;
            return adapter.TryParseIssueUrl(provider, uri) is { } issue
                ? (new Target(issue, provider, adapter), null)
                : (null, $"This is not the address of an issue on {provider.Name}.");
        }
        return (null, null);
    }

    /// <summary>Whether the run's repository reaches this provider itself, by one of its own two that <paramref name="within"/> accepts.</summary>
    private async Task<bool> UsesAsync(Guid runRepositoryId, RemoteProvider provider, Func<Own, bool> within)
    {
        if (await _providers.GetRepositoryByIdAsync(runRepositoryId) is not { } repository) return false;
        var (issues, code) = await OwnProvidersAsync(repository);
        return new[] { issues, code }.Any(own => own is not null && own.Provider.Id == provider.Id && within(own));
    }

    private async Task<string> RefusedAsync(Guid? repositoryId, string url)
        => repositoryId is { } id && await _providers.GetRepositoryByIdAsync(id) is { } repository
            ? $"{url} is not on a provider of {repository.Name}, so an agent cannot use it. {PersonCan}"
            : $"This work item has no repository, so an agent cannot use {url}. A person can link the issue on the work item.";

    private static string NoProvider(string url) => $"ILD has no provider for {url}, so it cannot read or comment on it.";

    private static string NotTheRuns(RemoteProvider provider)
        => $"This run's repository does not use {provider.Name} for this, so the run cannot reach it. {PersonCan}";

    private static string? UnusableAddress(string url)
    {
        if (!TryWebAddress(url, out _)) return "Give the issue's web address, starting with http:// or https://.";
        return url.Length > MaxUrlLength ? $"The address is longer than {MaxUrlLength} characters." : null;
    }
}
