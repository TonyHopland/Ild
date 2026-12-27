using ILD.Api.Contracts;
using ILD.Core.Services;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ILD.Api.Controllers;

[ApiController]
[Route("api/v1/[controller]")]
public class RepositoriesController : ControllerBase
{
    private readonly IRepositoryManager _repositoryManager;
    private readonly AppDbContext _db;
    private readonly IConnectionTester _connectionTester;
    private readonly IRepositoryAddressBook _addresses;
    private readonly IWorkItemNotifier _notifier;
    private readonly IWorkItemScheduler _scheduler;
    private readonly IIssueTracker _issues;

    public RepositoriesController(
        IRepositoryManager repositoryManager, AppDbContext db, IConnectionTester connectionTester, IRepositoryAddressBook addresses,
        IWorkItemNotifier notifier, IWorkItemScheduler scheduler, IIssueTracker issues)
    {
        _issues = issues;
        _repositoryManager = repositoryManager;
        _db = db;
        _connectionTester = connectionTester;
        _addresses = addresses;
        _notifier = notifier;
        _scheduler = scheduler;
    }

    /// <summary>Which items this ILD can start may have changed: boards re-read their cards and the scheduler looks again.</summary>
    private async Task AnnounceAddressesChangedAsync()
    {
        await _notifier.WorkItemBoardReorderedAsync(null);
        _scheduler.Pulse();
    }

    // The custom .env holds secrets, so it is never echoed back in plaintext by
    // this or any other collection payload — only whether one is set (mirrors the
    // provider API-key masking). The client re-sends the full text to change it and
    // sends null/empty to keep it. The one place the plaintext is readable is the
    // dedicated GET {id}/preview-env below, which a signed-in human can call to
    // prefill the editor.
    //
    // Package feeds are listed by name with whether the feed still exists; a feed's
    // PAT never appears here.
    private static object ToResponse(Repository r, IReadOnlySet<string> existingFeeds) => new
    {
        id = r.Id,
        name = r.Name,
        remoteProviderId = r.RemoteProviderId,
        issueProviderId = r.IssueProviderId,
        issueProject = r.IssueProject,
        cloneUrl = RepositoryManager.WithoutUserInfo(r.CloneUrl),
        cloneUrlHasCredentials = RepositoryManager.WithoutUserInfo(r.CloneUrl) != r.CloneUrl,
        address = RepositoryAddress.Normalize(r.CloneUrl),
        defaultBranch = r.DefaultBranch,
        worktreesPath = r.WorktreesPath,
        defaultIntakeStatus = r.DefaultIntakeStatus,
        hasPreviewEnv = !string.IsNullOrEmpty(r.PreviewEnv),
        keepPreviewData = r.KeepPreviewData,
        parallelism = r.Parallelism,
        defaultWorkItemPermissions = WorkItemPermissionMapping.ToRemote(r.DefaultWorkItemPermissions),
        packageFeeds = r.PackageFeeds
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .Select(s => new { name = s.Name, missing = !existingFeeds.Contains(s.NormalizedName) }),
        createdAt = r.CreatedAt,
        updatedAt = r.UpdatedAt,
    };

    private const string UnknownProviderError = "Invalid RemoteProviderId";

    private async Task<Guid?> FindProviderIdAsync(string? sent)
        => Guid.TryParse(sent, out var id) && await _db.RemoteProviders.AnyAsync(p => p.Id == id) ? id : null;

    private const string CredentialsInUrlError = "Clone URLs can't contain credentials. Put the token in the remote provider's API key.";

    private static bool HasCredentials(string? cloneUrl)
        => !string.IsNullOrEmpty(cloneUrl) && RepositoryManager.WithoutUserInfo(cloneUrl) != cloneUrl;

    [HttpGet]
    public async Task<IActionResult> GetAll([FromQuery] int skip = 0, [FromQuery] int take = 100)
    {
        if (skip < 0) skip = 0;
        if (take <= 0) take = 100;
        if (take > 500) take = 500;
        var items = await _db.Repositories.AsNoTracking().Include(r => r.PackageFeeds)
            .OrderBy(r => r.Name).ThenBy(r => r.Id).Skip(skip).Take(take).ToListAsync();
        var existingFeeds = await ExistingFeedsAsync();
        return Ok(items.Select(r => ToResponse(r, existingFeeds)));
    }

    [HttpGet("{id}")]
    public async Task<IActionResult> GetById(string id)
    {
        if (!Guid.TryParse(id, out var guid)) return BadRequest();
        var repo = await FindWithFeedsAsync(guid);
        return repo == null ? NotFound() : Ok(await ResponseAsync(repo));
    }

    [HttpPost("inspect-remote")]
    public async Task<IActionResult> InspectRemote([FromBody] InspectRemoteRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.CloneUrl))
            return BadRequest(new { error = "CloneUrl is required" });

        GitAuthOptions? auth = null;
        if (Guid.TryParse(request.RemoteProviderId, out var providerId))
        {
            var provider = await _db.RemoteProviders.AsNoTracking().FirstOrDefaultAsync(p => p.Id == providerId);
            if (provider != null)
                auth = new GitAuthOptions(request.CloneUrl, provider.ApiKey, provider.Type);
        }

        // Degrade gracefully: an unfetchable remote yields a null info, which we
        // return as empty fields so the user just fills them in by hand.
        var info = await _repositoryManager.InspectRemoteAsync(request.CloneUrl, auth: auth);
        return Ok(new InspectRemoteResponse
        {
            Name = info?.Name,
            DefaultBranch = info?.DefaultBranch,
        });
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] RepositorySaveRequest request)
    {
        if (await FindProviderIdAsync(request.RemoteProviderId) is not { } providerId)
            return BadRequest(new { error = UnknownProviderError });
        if (HasCredentials(request.CloneUrl))
            return BadRequest(new { error = CredentialsInUrlError });
        if (request.DefaultWorkItemPermissions is { } sent && sent.ToPermissions() is null)
            return BadRequest(new { error = WorkItemPermissionsRequest.Incomplete });
        var repo = new Repository
        {
            Id = Guid.NewGuid(),
            Name = request.Name,
            DefaultBranch = request.DefaultBranch,
            WorktreesPath = request.WorktreesPath,
            RemoteProviderId = providerId,
            DefaultIntakeStatus = request.DefaultIntakeStatus,
            PreviewEnv = string.IsNullOrEmpty(request.PreviewEnv) ? null : request.PreviewEnv,
            KeepPreviewData = request.KeepPreviewData ?? false,
            Parallelism = request.Parallelism ?? 0,
            CreatedAt = DateTime.UtcNow,
        };
        if (await SetCloneUrlAsync(repo, request.CloneUrl) is { } addressRefused)
            return addressRefused;
        if (await SelectFeedsAsync(repo, request.PackageFeeds) is { } feedsError)
            return BadRequest(new { error = feedsError });
        if (await SetIssuesAsync(repo, request) is { } issuesError)
            return BadRequest(new { error = issuesError });
        if (request.DefaultWorkItemPermissions?.ToPermissions() is { } defaults)
            repo.DefaultWorkItemPermissions = WorkItemPermissionMapping.ToEntity(defaults);
        _db.Repositories.Add(repo);
        await _db.SaveChangesAsync();
        await AnnounceAddressesChangedAsync();
        return CreatedAtAction(nameof(GetById), new { id = repo.Id }, await ResponseAsync(repo));
    }

    [HttpPut("{id}")]
    public async Task<IActionResult> Update(string id, [FromBody] RepositorySaveRequest request)
    {
        if (!Guid.TryParse(id, out var guid)) return BadRequest();
        var repo = await FindWithFeedsAsync(guid);
        if (repo == null) return NotFound();
        if (await FindProviderIdAsync(request.RemoteProviderId) is not { } providerId)
            return BadRequest(new { error = UnknownProviderError });
        // The UI only ever receives the URL without its credentials, so a save that
        // sends that back (or the stored one) leaves the stored URL alone.
        var urlUnchanged = request.CloneUrl == repo.CloneUrl
            || request.CloneUrl == RepositoryManager.WithoutUserInfo(repo.CloneUrl);
        if (!urlUnchanged && HasCredentials(request.CloneUrl))
            return BadRequest(new { error = CredentialsInUrlError });
        if (request.DefaultWorkItemPermissions is { } sent && sent.ToPermissions() is null)
            return BadRequest(new { error = WorkItemPermissionsRequest.Incomplete });
        var addressBefore = RepositoryAddress.Normalize(repo.CloneUrl);
        if (await SetCloneUrlAsync(repo, urlUnchanged ? repo.CloneUrl : request.CloneUrl) is { } addressRefused)
            return addressRefused;
        if (await SelectFeedsAsync(repo, request.PackageFeeds) is { } feedsError)
            return BadRequest(new { error = feedsError });
        repo.RemoteProviderId = providerId;
        if (await SetIssuesAsync(repo, request) is { } issuesError)
            return BadRequest(new { error = issuesError });
        repo.Name = request.Name;
        if (request.DefaultWorkItemPermissions?.ToPermissions() is { } defaults)
            repo.DefaultWorkItemPermissions = WorkItemPermissionMapping.ToEntity(defaults);
        repo.DefaultBranch = request.DefaultBranch;
        repo.WorktreesPath = request.WorktreesPath;
        repo.DefaultIntakeStatus = request.DefaultIntakeStatus;
        // Masked field: only overwrite when the client sends a new value, so a save
        // that leaves the textarea blank keeps the stored .env (mirrors ApiKey).
        if (!string.IsNullOrEmpty(request.PreviewEnv)) repo.PreviewEnv = request.PreviewEnv;
        if (request.KeepPreviewData is { } keepPreviewData) repo.KeepPreviewData = keepPreviewData;
        if (request.Parallelism is { } parallelism) repo.Parallelism = parallelism;
        repo.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        if (addressBefore != RepositoryAddress.Normalize(repo.CloneUrl)) await AnnounceAddressesChangedAsync();
        return Ok(await ResponseAsync(repo));
    }

    /// <summary>
    /// Give <paramref name="repo"/> its clone URL. Only a new one is checked, so a repository that broke a rule before the rule
    /// existed can still be saved. Returns the refusal, or null once it is staged on <paramref name="repo"/>.
    /// </summary>
    private async Task<IActionResult?> SetCloneUrlAsync(Repository repo, string cloneUrl)
    {
        if (cloneUrl == repo.CloneUrl) return null;
        if (RepositoryAddress.Normalize(cloneUrl) is not { } address)
            return BadRequest(new { error = "The clone URL has no repository address. It needs a host and a path, as in https://example.com/owner/repo." });

        if ((await _addresses.ReadAsync()).Matches(address).FirstOrDefault(id => id != repo.Id) is var holder && holder != Guid.Empty)
        {
            var name = await _db.Repositories.Where(r => r.Id == holder).Select(r => r.Name).FirstOrDefaultAsync();
            return Conflict(new { error = $"The repository '{name}' already has the address {address}." });
        }

        repo.CloneUrl = cloneUrl;
        return null;
    }

    /// <summary>
    /// Replace <paramref name="repo"/>'s feed selection with <paramref name="requested"/>
    /// (feed names, any case); null keeps it as it is. Every name must be an existing
    /// feed, except one the repository already selects: a feed deleted since it was
    /// selected can be kept, to resolve again if it is recreated. Returns why the
    /// selection is refused, or null once it is staged on <paramref name="repo"/>.
    /// </summary>
    private async Task<string?> SelectFeedsAsync(Repository repo, List<string>? requested)
    {
        if (requested is null)
            return null;

        var feeds = await _db.PackageFeeds.AsNoTracking()
            .Select(f => new { f.NormalizedName, f.Name })
            .ToDictionaryAsync(f => f.NormalizedName, f => f.Name, StringComparer.Ordinal);
        var selection = new List<RepositoryPackageFeed>();
        foreach (var name in requested.Select(n => (n ?? string.Empty).Trim()).Where(n => n.Length > 0))
        {
            var normalized = PackageFeed.Normalize(name);
            if (selection.Any(s => s.NormalizedName == normalized))
                continue;
            var kept = repo.PackageFeeds.FirstOrDefault(s => s.NormalizedName == normalized);
            if (!feeds.TryGetValue(normalized, out var feedName) && kept is null)
                return $"There is no package feed named '{name}'";
            selection.Add(kept ?? new RepositoryPackageFeed { RepositoryId = repo.Id, Name = feedName!, NormalizedName = normalized });
        }

        repo.PackageFeeds.RemoveAll(s => !selection.Contains(s));
        repo.PackageFeeds.AddRange(selection.Where(s => !repo.PackageFeeds.Contains(s)));
        return null;
    }

    /// <summary>
    /// Stage where <paramref name="repo"/>'s issues are. A null field keeps the stored value and an empty provider means with the
    /// code. Returns why the choice is refused, or null once it is staged.
    /// </summary>
    private async Task<string?> SetIssuesAsync(Repository repo, RepositorySaveRequest request)
    {
        var providerId = repo.IssueProviderId;
        if (request.IssueProviderId is { } sent)
        {
            if (string.IsNullOrWhiteSpace(sent))
            {
                (repo.IssueProviderId, repo.IssueProject) = (null, null);
                return null;
            }
            if (!Guid.TryParse(sent, out var parsed)) return "Invalid IssueProviderId";
            providerId = parsed;
        }
        var project = (request.IssueProject ?? repo.IssueProject)?.Trim();
        if (providerId is not { } chosen) return null;
        if (chosen == repo.RemoteProviderId)
            return "The issue provider is the code provider. Leave the issues with the code, or pick another provider.";
        if (chosen == repo.IssueProviderId && project == repo.IssueProject) return null;
        if (await _issues.CheckProjectAsync(chosen, project ?? string.Empty) is { } refused) return refused;
        (repo.IssueProviderId, repo.IssueProject) = (chosen, project);
        return null;
    }

    private Task<Repository?> FindWithFeedsAsync(Guid id)
        => _db.Repositories.Include(r => r.PackageFeeds).FirstOrDefaultAsync(r => r.Id == id);

    private async Task<IReadOnlySet<string>> ExistingFeedsAsync()
        => (await _db.PackageFeeds.AsNoTracking().Select(f => f.NormalizedName).ToListAsync()).ToHashSet(StringComparer.Ordinal);

    private async Task<object> ResponseAsync(Repository repo) => ToResponse(repo, await ExistingFeedsAsync());

    // Reading and clearing the custom .env sit on their own sub-resource rather than
    // widening the repository payload: one narrow, auditable surface. Like every
    // endpoint outside the agent controllers it is user-only under the fallback policy,
    // so an agent presenting the service token gets a 403 here.

    [HttpGet("{id}/preview-env")]
    public async Task<IActionResult> GetPreviewEnv(string id)
    {
        if (!Guid.TryParse(id, out var guid)) return BadRequest();
        var repo = await _db.Repositories.AsNoTracking().FirstOrDefaultAsync(r => r.Id == guid);
        // Decrypted transparently on read by the EF value converter.
        return repo == null ? NotFound() : Ok(new { previewEnv = repo.PreviewEnv });
    }

    // The PUT above treats an empty PreviewEnv as "keep what is stored", so removing
    // the .env needs its own verb; the editor prefills the real text and calls this
    // when the user empties it.
    [HttpDelete("{id}/preview-env")]
    public async Task<IActionResult> ClearPreviewEnv(string id)
    {
        if (!Guid.TryParse(id, out var guid)) return BadRequest();
        var repo = await FindWithFeedsAsync(guid);
        if (repo == null) return NotFound();
        repo.PreviewEnv = null;
        repo.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return Ok(await ResponseAsync(repo));
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(string id)
    {
        if (!Guid.TryParse(id, out var guid)) return BadRequest();
        var repo = await _db.Repositories.FindAsync(guid);
        if (repo == null) return NotFound();
        _db.Repositories.Remove(repo);
        await _db.SaveChangesAsync();
        await AnnounceAddressesChangedAsync();
        return NoContent();
    }

    [HttpPost("{id}/test")]
    public async Task<IActionResult> Test(string id, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(id, out var guid)) return BadRequest();
        var repo = await _db.Repositories.AsNoTracking().FirstOrDefaultAsync(r => r.Id == guid, cancellationToken);
        if (repo == null) return NotFound();
        var provider = await _db.RemoteProviders.AsNoTracking().FirstOrDefaultAsync(p => p.Id == repo.RemoteProviderId, cancellationToken);
        return Ok(await _connectionTester.TestRepositoryAsync(repo, provider, cancellationToken));
    }
}
