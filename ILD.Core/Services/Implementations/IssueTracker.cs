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
    private const string NoRepository = "This work item has no repository, so it cannot have a linked issue.";
    private const string ProviderFailed = "The provider request failed.";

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

    public async Task<IssueUrlCheck> CheckUrlAsync(Guid? repositoryId, string url, CancellationToken ct = default)
    {
        var resolved = await ResolveAsync(repositoryId, url);
        if (resolved.Error is not null) return new(null, resolved.Error);
        var problem = await CheckIssueAsync(resolved, url, ct);
        return problem is not null ? new(null, problem) : new(resolved.Issue!.WebUrl, null);
    }

    public async Task<RemoteIssueResult<RemoteIssue>> GetAsync(Guid? repositoryId, string issueUrl, CancellationToken ct = default)
    {
        var resolved = await ResolveAsync(repositoryId, issueUrl);
        if (resolved.Error is not null) return RemoteIssueResult<RemoteIssue>.Failure(resolved.Error);
        try
        {
            return await resolved.Adapter!.GetIssueAsync(_http, resolved.Provider!, resolved.Issue!, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "Reading issue {IssueUrl} failed", issueUrl);
            return RemoteIssueResult<RemoteIssue>.Failure(ProviderFailed);
        }
    }

    public async Task<RemoteIssueResult<RemoteIssuePage>> ListAsync(
        Guid repositoryId, string? scope, RemoteIssueQuery query, CancellationToken ct = default)
    {
        var (repository, provider, adapter, home) = await HomeAsync(repositoryId);
        if (repository is null || provider is null || adapter is null || home is null)
            return RemoteIssueResult<RemoteIssuePage>.Failure(
                repository is null ? "No such repository." : "No remote provider is configured for this repository.");
        if (adapter.TryResolveIssueScope(home, scope) is not { } tracker)
            return RemoteIssueResult<RemoteIssuePage>.Failure(
                $"'{scope}' is not a tracker on {provider.Name}, the provider of {repository.Name}. Name another repository as owner/repo, or on Azure DevOps a project of the same organisation.");
        try
        {
            return await adapter.ListIssuesAsync(_http, provider, tracker, query, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "Listing issues for repository {RepositoryId} failed", repositoryId);
            return RemoteIssueResult<RemoteIssuePage>.Failure(ProviderFailed);
        }
    }

    public async Task<RemoteIssueCommentResult> CommentAsync(Guid? repositoryId, string issueUrl, string body, CancellationToken ct = default)
    {
        var resolved = await ResolveAsync(repositoryId, issueUrl);
        if (resolved.Error is not null) return new RemoteIssueCommentResult(false, null, resolved.Error);
        try
        {
            if (await resolved.Adapter!.CheckIssueAsync(_http, resolved.Provider!, resolved.Issue!, ct) is { } problem)
                return new RemoteIssueCommentResult(false, null, problem);
            return await resolved.Adapter!.CreateIssueCommentAsync(_http, resolved.Provider!, resolved.Issue!, body, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "Commenting on issue {IssueUrl} failed", issueUrl);
            return new RemoteIssueCommentResult(false, null, ProviderFailed);
        }
    }

    private async Task<string?> CheckIssueAsync(Resolved resolved, string url, CancellationToken ct)
    {
        try
        {
            return await resolved.Adapter!.CheckIssueAsync(_http, resolved.Provider!, resolved.Issue!, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "Checking issue {IssueUrl} failed", url);
            return ProviderFailed;
        }
    }

    private sealed record Resolved(RemoteIssueRef? Issue, RemoteProvider? Provider, IRemoteGitProviderAdapter? Adapter, string? Error);

    private async Task<Resolved> ResolveAsync(Guid? repositoryId, string url)
    {
        if (repositoryId is not { } id || id == Guid.Empty) return new(null, null, null, NoRepository);
        var (repository, provider, adapter, home) = await HomeAsync(id);
        if (repository is null || provider is null || adapter is null || home is null)
            return new(null, null, null, repository is null
                ? "The work item's repository no longer exists."
                : "No remote provider is configured for this repository.");

        var refused = new Resolved(null, null, null, $"This issue is not on {provider.Name}, the provider of {repository.Name}.");
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
            return refused;
        return adapter.TryParseIssueUrl(provider, uri, home) is { } issue ? new(issue, provider, adapter, null) : refused;
    }

    private async Task<(Repository? Repository, RemoteProvider? Provider, IRemoteGitProviderAdapter? Adapter, ResolvedRemoteRepository? Home)>
        HomeAsync(Guid repositoryId)
    {
        if (await _providers.GetRepositoryByIdAsync(repositoryId) is not { } repository) return default;
        if (await _providers.GetRemoteProviderByIdAsync(repository.RemoteProviderId) is not { } provider) return (repository, null, null, null);
        var adapter = _adapters.FirstOrDefault(a => a.ProviderType.Equals(provider.Type, StringComparison.OrdinalIgnoreCase));
        var home = Uri.TryCreate(repository.CloneUrl, UriKind.Absolute, out var cloneUri) ? adapter?.TryResolve(provider, cloneUri) : null;
        return (repository, provider, adapter, home);
    }
}
