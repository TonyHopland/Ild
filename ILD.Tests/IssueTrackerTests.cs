using System.Net;
using System.Text.Json;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.RemoteProviders;
using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Tests.Fakes;

namespace ILD.Tests;

/// <summary>
/// Reading, listing and commenting on issues, and which provider an address goes to (ADR-0046), per
/// provider, with the forge's answers stubbed.
/// </summary>
public class IssueTrackerTests : IDisposable
{
    private readonly TestDb _db = new();
    private Guid _repositoryId;

    public void Dispose() => _db.Dispose();

    private IssueTracker Tracker(RoutingHttpHandler handler, string type, string providerUrl, string cloneUrl)
    {
        var provider = new RemoteProvider { Id = Guid.NewGuid(), Name = $"{type} provider", Type = type, Url = providerUrl, ApiKey = "k" };
        _db.Context.RemoteProviders.Add(provider);
        _repositoryId = Guid.NewGuid();
        _db.Context.Repositories.Add(new Repository { Id = _repositoryId, Name = "main-repo", CloneUrl = cloneUrl, RemoteProviderId = provider.Id });
        _db.Context.SaveChanges();
        return new IssueTracker(
            _db.Providers,
            [new ForgejoRemoteGitProviderAdapter(), new GitHubRemoteGitProviderAdapter(), new AzureDevOpsRemoteGitProviderAdapter()],
            new HttpClient(handler));
    }

    /// <summary>An existing issue on each family of provider, which is what saying an address names one is checked against.</summary>
    private static RoutingHttpHandler Existing(RoutingHttpHandler? handler = null)
        => (handler ?? new RoutingHttpHandler())
            .Map(u => System.Text.RegularExpressions.Regex.IsMatch(u, @"/repos/[^/]+/[^/]+/issues/\d+$"), () => GitHubIssue)
            .Map(u => u.Contains("/_apis/wit/workItems/42?", StringComparison.Ordinal), () => AzureWorkItem);

    private const string GitHubIssue = """
        {"number":12,"title":"Crash on save","body":"It crashes.","state":"open","html_url":"https://github.com/o/tracker/issues/12",
         "user":{"login":"alice"},"created_at":"2026-01-02T03:04:05Z","updated_at":"2026-01-03T03:04:05Z","labels":[{"name":"bug"},{"name":"p1"}]}
        """;

    private const string Comments = """
        [{"id":5,"body":"Seen it too.","user":{"login":"bob"},"created_at":"2026-01-04T00:00:00Z","html_url":"https://github.com/o/tracker/issues/12#issuecomment-5"}]
        """;

    // ---- which addresses are accepted ----

    public static TheoryData<string, string, string, string, string> Accepted => new()
    {
        { "GitHub", "https://github.com", "https://github.com/o/main-repo.git", "https://github.com/o/tracker/issues/12#issuecomment-1", "https://github.com/o/tracker/issues/12" },
        { "Forgejo", "https://forge.test", "https://forge.test/o/main-repo.git", "https://forge.test/o/tracker/issues/12?x=1", "https://forge.test/o/tracker/issues/12" },
        { "AzureDevOps", "https://dev.azure.com", "https://dev.azure.com/contoso/proj/_git/main-repo", "https://dev.azure.com/contoso/other/_workitems/edit/42?view=1", "https://dev.azure.com/contoso/other/_workitems/edit/42" },
    };

    [Theory]
    [MemberData(nameof(Accepted))]
    public async Task An_issue_on_the_repositorys_provider_is_accepted_in_canonical_form_even_in_another_repository_or_project(
        string type, string providerUrl, string cloneUrl, string pasted, string canonical)
    {
        var tracker = Tracker(Existing(), type, providerUrl, cloneUrl);

        var check = await tracker.CheckUrlAsync(_repositoryId, pasted, IssueReach.Repository, TestContext.Current.CancellationToken);

        Assert.Equal(canonical, check.Url);
        Assert.Null(check.Error);
    }

    public static TheoryData<string, string, string, string> Uncovered => new()
    {
        { "GitHub", "https://github.com", "https://github.com/o/main-repo.git", "https://elsewhere.test/o/tracker/issues/12" },
        { "Forgejo", "https://forge.test", "https://forge.test/o/main-repo.git", "https://other-forge.test/o/tracker/issues/12" },
        { "Forgejo", "https://forge.test", "https://forge.test/o/main-repo.git", "not a url" },
        { "AzureDevOps", "https://dev.azure.com", "https://dev.azure.com/contoso/proj/_git/main-repo", "https://dev.azure.com/fabrikam/proj/_workitems/edit/42" },
        { "AzureDevOps", "https://dev.azure.com", "https://dev.azure.com/contoso/proj/_git/main-repo", "https://github.com/o/tracker/issues/12" },
    };

    [Theory]
    [MemberData(nameof(Uncovered))]
    public async Task An_address_the_repositorys_providers_do_not_cover_is_refused_to_an_agent_without_a_call(
        string type, string providerUrl, string cloneUrl, string pasted)
    {
        var handler = new RoutingHttpHandler();
        var tracker = Tracker(handler, type, providerUrl, cloneUrl);

        var check = await tracker.CheckUrlAsync(_repositoryId, pasted, IssueReach.Repository, TestContext.Current.CancellationToken);

        Assert.Null(check.Url);
        Assert.StartsWith($"{pasted} is not on a provider of main-repo", check.Error);
        Assert.Empty(handler.Calls);
    }

    [Theory]
    [InlineData("GitHub", "https://github.com", "https://github.com/o/main-repo.git", "https://github.com/o/tracker/pull/12")]
    [InlineData("AzureDevOps", "https://dev.azure.com", "https://dev.azure.com/contoso/proj/_git/main-repo", "https://dev.azure.com/contoso/proj/_git/main-repo/pullrequest/3")]
    public async Task A_covered_address_that_is_no_issue_is_refused_to_a_person_too(string type, string providerUrl, string cloneUrl, string pasted)
    {
        var tracker = Tracker(new RoutingHttpHandler(), type, providerUrl, cloneUrl);

        var check = await tracker.CheckUrlAsync(_repositoryId, pasted, IssueReach.Any, TestContext.Current.CancellationToken);

        Assert.Null(check.Url);
        Assert.Equal($"This is not the address of an issue on {type} provider.", check.Error);
    }

    [Fact]
    public async Task A_person_may_link_an_address_no_provider_covers_and_it_is_never_called()
    {
        var handler = new RoutingHttpHandler();
        var tracker = Tracker(handler, "GitHub", "https://github.com", "https://github.com/o/main-repo.git");

        var check = await tracker.CheckUrlAsync(null, " https://jira.test/browse/ABC-1 ", IssueReach.Any, TestContext.Current.CancellationToken);

        Assert.Equal(("https://jira.test/browse/ABC-1", null, false), (check.Url, check.Error, check.Covered));
        Assert.Empty(handler.Calls);
    }

    [Theory]
    [InlineData("jira ABC-1", "http")]
    [InlineData("https://ada:secret@jira.test/browse/ABC-1", "password")]
    [InlineData("https://ada:secret@github.com/o/main-repo/issues/1", "password")]
    public async Task An_address_that_cannot_be_stored_is_refused_covered_or_not(string pasted, string refusal)
    {
        var handler = Existing();
        var tracker = Tracker(handler, "GitHub", "https://github.com", "https://github.com/o/main-repo.git");

        var check = await tracker.CheckUrlAsync(_repositoryId, pasted, IssueReach.Any, TestContext.Current.CancellationToken);

        Assert.Null(check.Url);
        Assert.Contains(refusal, check.Error);
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task A_provider_whose_clone_URL_gives_no_project_still_covers_a_persons_link()
    {
        var handler = Existing();
        var tracker = Tracker(handler, "GitHub", "https://github.com", "git@github.com:o/main-repo.git");
        // Sorts before the code provider by name, and still comes after it.
        AddProvider("AAA", "GitHub", "https://github.com");

        var check = await tracker.CheckUrlAsync(_repositoryId, "https://github.com/o/tracker/issues/12", IssueReach.Any, TestContext.Current.CancellationToken);

        Assert.True(check.Covered);
        Assert.Equal("https://github.com/o/tracker/issues/12", check.Url);
        Assert.Equal([("api.github.com", "Bearer k")], handler.Logins);
    }

    [Theory]
    // Ways of naming another organisation past the check.
    [InlineData("https://ado.test/tfs/CollA", "https://ado.test/tfs/CollA/..%2FCollB/_workitems/edit/5")]
    [InlineData("https://dev.azure.com/OrgA", "https://dev.azure.com/OrgA/..%2FOrgB/P/_workitems/edit/5")]
    [InlineData("https://dev.azure.com/OrgA", "https://dev.azure.com/OrgA/P/more/_workitems/edit/5")]
    public async Task Azure_DevOps_login_stays_in_the_organisation_or_collection_of_its_provider(string providerUrl, string pasted)
    {
        var handler = new RoutingHttpHandler();
        var tracker = Tracker(handler, "AzureDevOps", providerUrl, $"{providerUrl}/P/_git/main-repo");

        var check = await tracker.CheckUrlAsync(_repositoryId, pasted, IssueReach.Any, TestContext.Current.CancellationToken);

        Assert.True(check.Covered);
        Assert.NotNull(check.Error);
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task A_work_item_without_a_repository_cannot_be_linked_by_an_agent()
    {
        var tracker = Tracker(new RoutingHttpHandler(), "GitHub", "https://github.com", "https://github.com/o/main-repo.git");

        var check = await tracker.CheckUrlAsync(null, "https://github.com/o/tracker/issues/12", IssueReach.Repository, TestContext.Current.CancellationToken);

        Assert.Contains("no repository", check.Error);
    }

    // ---- which provider an address goes to ----

    private Guid AddProvider(string name, string type, string url)
    {
        var id = Guid.NewGuid();
        _db.Context.RemoteProviders.Add(new RemoteProvider { Id = id, Name = name, Type = type, Url = url, ApiKey = name });
        _db.Context.SaveChanges();
        return id;
    }

    private static string Basic(string key) => "Basic " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($":{key}"));

    [Fact]
    public async Task Each_address_goes_to_the_first_provider_that_covers_it_with_that_providers_login_only()
    {
        var handler = new RoutingHttpHandler();
        var tracker = Tracker(handler, "GitHub", "https://github.com", "https://github.com/o/main-repo.git");
        // Sorts before the code provider by name, and still comes after it.
        AddProvider("AAA", "GitHub", "https://github.com");
        // Two others cover one server, and the first by name is used.
        AddProvider("Zulu", "Forgejo", "https://forge.test");
        AddProvider("Alpha", "Forgejo", "https://forge.test");
        var backlog = AddProvider("Backlog", "AzureDevOps", "https://dev.azure.com");
        AddProvider("Fabrikam", "AzureDevOps", "https://dev.azure.com/fabrikam");
        var repository = _db.Context.Repositories.Single();
        (repository.IssueProviderId, repository.IssueProject) = (backlog, "contoso/Old Backlog");
        await _db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
        string[] addresses =
        [
            "https://github.com/o/tracker/issues/1",
            "https://dev.azure.com/contoso/proj/_workitems/edit/2",
            "https://dev.azure.com/fabrikam/proj/_workitems/edit/3",
            "https://forge.test/o/tracker/issues/4",
        ];

        foreach (var address in addresses)
            await tracker.GetAsync(_repositoryId, address, IssueReach.Any, ct: TestContext.Current.CancellationToken);
        await tracker.ListAsync(_repositoryId, null, new RemoteIssueQuery("open", [], null, 1, 30), ct: TestContext.Current.CancellationToken);

        Assert.Equal(
            [
                ("api.github.com", "Bearer k"),
                ("dev.azure.com", Basic("Backlog")),
                ("dev.azure.com", Basic("Fabrikam")),
                ("forge.test", "token Alpha"),
                ("dev.azure.com", Basic("Backlog")),
            ],
            handler.Logins);
        Assert.Contains("/contoso/Old Backlog/_apis/wit/wiql", handler.Calls[^1].Url);
    }

    [Fact]
    public async Task Each_collection_of_an_Azure_DevOps_server_gets_its_own_providers_login()
    {
        var handler = new RoutingHttpHandler();
        var tracker = Tracker(handler, "GitHub", "https://github.com", "https://github.com/o/main-repo.git");
        AddProvider("CollA", "AzureDevOps", "https://ado.test/tfs/CollA");
        AddProvider("CollB", "AzureDevOps", "https://ado.test/tfs/CollB");

        await tracker.GetAsync(_repositoryId, "https://ado.test/tfs/CollB/P/_workitems/edit/5", IssueReach.Any, ct: TestContext.Current.CancellationToken);

        Assert.Equal([("ado.test", Basic("CollB"))], handler.Logins);
    }

    [Fact]
    public async Task The_issue_provider_comes_before_a_code_provider_on_the_same_server()
    {
        var handler = new RoutingHttpHandler();
        var tracker = Tracker(handler, "GitHub", "https://github.com", "https://github.com/o/main-repo.git");
        var repository = _db.Context.Repositories.Single();
        (repository.IssueProviderId, repository.IssueProject) = (AddProvider("Issues", "GitHub", "https://github.com"), "o/tracker");
        await _db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        await tracker.GetAsync(_repositoryId, "https://github.com/o/tracker/issues/1", IssueReach.Repository, ct: TestContext.Current.CancellationToken);

        Assert.Equal([("api.github.com", "Bearer Issues")], handler.Logins);
    }

    [Fact]
    public async Task A_run_is_refused_another_organisation_through_the_provider_it_shares()
    {
        var handler = new RoutingHttpHandler();
        var tracker = Tracker(handler, "AzureDevOps", "https://dev.azure.com", "https://dev.azure.com/contoso/proj/_git/main-repo");
        var other = Guid.NewGuid();
        _db.Context.Repositories.Add(new Repository
        {
            Id = other, Name = "theirs", CloneUrl = "https://dev.azure.com/fabrikam/proj/_git/theirs",
            RemoteProviderId = _db.Context.RemoteProviders.Single().Id,
        });
        await _db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var read = await tracker.GetAsync(other, "https://dev.azure.com/fabrikam/proj/_workitems/edit/2", IssueReach.Repository, _repositoryId, TestContext.Current.CancellationToken);
        var listed = await tracker.ListAsync(other, null, new RemoteIssueQuery("open", [], null, 1, 30), _repositoryId, TestContext.Current.CancellationToken);

        Assert.Contains("does not use", read.Error);
        Assert.Contains("does not use", listed.Error);
        Assert.Empty(handler.Calls);
    }

    // ---- GitHub ----

    [Fact]
    public async Task GitHub_reads_an_issue_with_its_comments_through_the_provider_credentials()
    {
        var handler = new RoutingHttpHandler()
            .Map(u => u.EndsWith("/issues/12/comments?per_page=100&limit=100&page=1", StringComparison.Ordinal), () => Comments)
            .Map(u => u.EndsWith("/repos/o/tracker/issues/12", StringComparison.Ordinal), () => GitHubIssue);
        var tracker = Tracker(handler, "GitHub", "https://github.com", "https://github.com/o/main-repo.git");

        var read = await tracker.GetAsync(_repositoryId, "https://github.com/o/tracker/issues/12", IssueReach.Repository, ct: TestContext.Current.CancellationToken);

        var issue = read.Value!;
        Assert.Equal("Crash on save", issue.Title);
        Assert.Equal("It crashes.", issue.Description);
        Assert.Equal("open", issue.State);
        Assert.Equal(["bug", "p1"], issue.Labels);
        Assert.Equal("alice", issue.Author);
        var comment = Assert.Single(issue.Comments);
        Assert.Equal(("bob", "Seen it too."), (comment.Author, comment.Body));
        Assert.StartsWith("https://api.github.com/repos/o/tracker/issues/12", handler.Urls.First());
    }

    [Fact]
    public async Task GitHub_refuses_to_read_a_pull_request_as_an_issue()
    {
        var handler = new RoutingHttpHandler().Map(u => u.Contains("/issues/12", StringComparison.Ordinal),
            () => GitHubIssue.Replace("\"labels\"", "\"pull_request\":{},\"labels\""));
        var tracker = Tracker(handler, "GitHub", "https://github.com", "https://github.com/o/main-repo.git");

        var read = await tracker.GetAsync(_repositoryId, "https://github.com/o/tracker/issues/12", IssueReach.Repository, ct: TestContext.Current.CancellationToken);

        Assert.False(read.Ok);
        Assert.Contains("pull request", read.Error);
    }

    [Fact]
    public async Task GitHub_lists_the_repositorys_open_issues_without_its_pull_requests_with_labels_and_a_page()
    {
        var handler = new RoutingHttpHandler().Map(u => u.Contains("/repos/o/main-repo/issues?", StringComparison.Ordinal), () => """
            [{"number":3,"title":"A","state":"open","html_url":"https://github.com/o/main-repo/issues/3","user":{"login":"a"},"updated_at":"2026-02-01T00:00:00Z","comments":2,"labels":[{"name":"bug"}]},
             {"number":4,"title":"A pull","state":"open","html_url":"https://github.com/o/main-repo/pull/4","pull_request":{},"labels":[]}]
            """);
        var tracker = Tracker(handler, "GitHub", "https://github.com", "https://github.com/o/main-repo.git");

        var listed = await tracker.ListAsync(_repositoryId, null, new RemoteIssueQuery("open", ["bug"], null, 2, 50), ct: TestContext.Current.CancellationToken);

        var row = Assert.Single(listed.Value!.Issues);
        Assert.Equal(("3", "A", 2), (row.Number, row.Title, row.CommentCount));
        Assert.False(listed.Value.HasMore);
        var url = Assert.Single(handler.Urls);
        Assert.Contains("state=open", url);
        Assert.Contains("labels=bug", url);
        Assert.Contains("page=2", url);
        Assert.Contains("per_page=50", url);
        Assert.DoesNotContain("limit=", url);
    }

    [Fact]
    public async Task GitHub_searches_text_through_the_search_api_scoped_to_issues_of_the_named_repository()
    {
        var handler = new RoutingHttpHandler().Map(u => u.Contains("/search/issues?", StringComparison.Ordinal),
            () => """{"items":[{"number":9,"title":"Login fails","state":"open","html_url":"https://github.com/o/tracker/issues/9","labels":[]}]}""");
        var tracker = Tracker(handler, "GitHub", "https://github.com", "https://github.com/o/main-repo.git");

        var listed = await tracker.ListAsync(_repositoryId, "o/tracker", new RemoteIssueQuery("open", [], "login", 1, 30), ct: TestContext.Current.CancellationToken);

        Assert.Equal("9", Assert.Single(listed.Value!.Issues).Number);
        var query = Uri.UnescapeDataString(Assert.Single(handler.Urls));
        Assert.Contains("repo:o/tracker is:issue state:open login", query);
    }

    [Fact]
    public async Task GitHub_posts_a_comment_and_returns_its_address()
    {
        var handler = Existing(new RoutingHttpHandler()).MapMethod(HttpMethod.Post, u => u.EndsWith("/repos/o/tracker/issues/12/comments", StringComparison.Ordinal),
            () => """{"id":77,"html_url":"https://github.com/o/tracker/issues/12#issuecomment-77"}""");
    }

    [Fact]
    public async Task A_refused_comment_comes_back_as_a_message_not_an_exception()
    {
        var handler = new RoutingHttpHandler().MapUrl(_ => true, _ => new HttpResponseMessage(HttpStatusCode.Forbidden));
        var tracker = Tracker(handler, "GitHub", "https://github.com", "https://github.com/o/main-repo.git");

        var posted = await tracker.CommentAsync(_repositoryId, "https://github.com/o/tracker/issues/12", "x", TestContext.Current.CancellationToken);

        Assert.False(posted.Ok);
        Assert.Contains("HTTP 403", posted.Message);
    }

    [Fact]
    public async Task An_unreachable_provider_is_an_answer_for_the_agent()
    {
        var tracker = new IssueTracker(
            Seeded("GitHub", "https://github.com", "https://github.com/o/main-repo.git"),
            [new GitHubRemoteGitProviderAdapter()],
            new HttpClient(new ThrowingHandler()));

        var read = await tracker.GetAsync(_repositoryId, "https://github.com/o/tracker/issues/12", IssueReach.Repository, ct: TestContext.Current.CancellationToken);

        Assert.False(read.Ok);
        Assert.Equal("The provider request failed.", read.Error);
    }

    private ILD.Data.Stores.Interfaces.IProviderStore Seeded(string type, string providerUrl, string cloneUrl)
    {
        Tracker(new RoutingHttpHandler(), type, providerUrl, cloneUrl);
        return _db.Providers;
    }

    // ---- Forgejo ----

    [Fact]
    public async Task Forgejo_reads_lists_and_comments_on_its_own_api_base()
    {
        var handler = new RoutingHttpHandler()
            .MapMethod(HttpMethod.Post, u => u.EndsWith("/issues/12/comments", StringComparison.Ordinal), () => """{"id":1,"html_url":"https://forge.test/o/tracker/issues/12#issuecomment-1"}""")
            .Map(u => u.Contains("/issues/12/comments?", StringComparison.Ordinal), () => Comments)
            .Map(u => u.EndsWith("/repos/o/tracker/issues/12", StringComparison.Ordinal), () => GitHubIssue)
            .Map(u => u.Contains("/repos/o/main-repo/issues?", StringComparison.Ordinal),
                () => """[{"number":5,"title":"B","state":"closed","html_url":"https://forge.test/o/main-repo/issues/5","comments":0,"labels":[]}]""");
        var tracker = Tracker(handler, "Forgejo", "https://forge.test", "https://forge.test/o/main-repo.git");

        var read = await tracker.GetAsync(_repositoryId, "https://forge.test/o/tracker/issues/12", IssueReach.Repository, ct: TestContext.Current.CancellationToken);
        var listed = await tracker.ListAsync(_repositoryId, null, new RemoteIssueQuery("closed", [], "crash", 1, 30), ct: TestContext.Current.CancellationToken);
        var posted = await tracker.CommentAsync(_repositoryId, "https://forge.test/o/tracker/issues/12", "hi", TestContext.Current.CancellationToken);

        Assert.Equal("Crash on save", read.Value!.Title);
        Assert.Equal("5", Assert.Single(listed.Value!.Issues).Number);
        Assert.True(posted.Ok);
        Assert.All(handler.Urls, u => Assert.StartsWith("https://forge.test/api/v1/repos/o/", u));
        var listUrl = handler.Urls.Single(u => u.Contains("/main-repo/issues?", StringComparison.Ordinal));
        Assert.Contains("type=issues", listUrl);
        Assert.Contains("state=closed", listUrl);
        Assert.Contains("q=crash", listUrl);
        Assert.Contains("limit=30", listUrl);
    }

    [Fact]
    public async Task A_scope_that_is_not_owner_slash_repo_is_refused_for_listing()
    {
        var tracker = Tracker(new RoutingHttpHandler(), "Forgejo", "https://forge.test", "https://forge.test/o/main-repo.git");

        var listed = await tracker.ListAsync(_repositoryId, "../etc", new RemoteIssueQuery("open", [], null, 1, 30), ct: TestContext.Current.CancellationToken);

        Assert.False(listed.Ok);
        Assert.Contains("not a tracker on Forgejo provider", listed.Error);
    }

    // ---- Azure DevOps ----

    private const string AzureWorkItem = """
        {"id":42,"fields":{"System.WorkItemType":"User Story","System.Title":"Add export","System.Description":"<div>Please <b>add</b> export.<br>Soon.</div>","System.State":"Active",
         "System.Tags":"ui; export","System.CreatedBy":{"displayName":"Carol"},"System.CreatedDate":"2026-03-01T00:00:00Z","System.ChangedDate":"2026-03-02T00:00:00Z","System.CommentCount":1}}
        """;

    [Fact]
    public async Task Azure_DevOps_reads_a_work_item_as_an_issue_with_plain_text_and_its_comments()
    {
        var handler = new RoutingHttpHandler()
            .Map(u => u.Contains("/_apis/wit/workItems/42/comments?", StringComparison.Ordinal),
                () => """{"comments":[{"id":3,"text":"<p>Agreed</p>","createdBy":{"displayName":"Dan"},"createdDate":"2026-03-03T00:00:00Z"}]}""")
            .Map(u => u.Contains("/_apis/wit/workItems/42?", StringComparison.Ordinal), () => AzureWorkItem);
        var tracker = Tracker(handler, "AzureDevOps", "https://dev.azure.com", "https://dev.azure.com/contoso/proj/_git/main-repo");

        var read = await tracker.GetAsync(_repositoryId, "https://dev.azure.com/contoso/other/_workitems/edit/42", IssueReach.Repository, ct: TestContext.Current.CancellationToken);

        var issue = read.Value!;
        Assert.Equal(("Add export", "Active", "Carol"), (issue.Title, issue.State, issue.Author));
        Assert.Equal("Please add export.\nSoon.", issue.Description);
        Assert.Equal(["ui", "export"], issue.Labels);
        Assert.Equal("https://dev.azure.com/contoso/other/_workitems/edit/42", issue.Url);
        var comment = Assert.Single(issue.Comments);
        Assert.Equal(("Dan", "Agreed"), (comment.Author, comment.Body));
        Assert.All(handler.Urls, u => Assert.StartsWith("https://dev.azure.com/contoso/other/_apis/wit/workItems/42", u));
    }

    [Fact]
    public async Task Azure_DevOps_lists_open_user_stories_and_bugs_of_the_repositorys_project_through_a_query()
    {
        var handler = new RoutingHttpHandler()
            .Map(u => u.Contains("/_apis/wit/wiql?", StringComparison.Ordinal), () => """{"workItems":[{"id":42},{"id":43},{"id":44}]}""")
            .Map(u => u.Contains("/_apis/wit/workitemsbatch?", StringComparison.Ordinal), () => """
                {"value":[{"id":43,"fields":{"System.Title":"Second","System.State":"New","System.Tags":""}},{"id":42,"fields":{"System.Title":"First","System.State":"Active","System.Tags":"ui","System.CommentCount":2}}]}
                """);
        var tracker = Tracker(handler, "AzureDevOps", "https://dev.azure.com", "https://dev.azure.com/contoso/proj/_git/main-repo");

        var listed = await tracker.ListAsync(_repositoryId, null, new RemoteIssueQuery("open", ["ui"], "export", 1, 2), ct: TestContext.Current.CancellationToken);

        Assert.Equal(["42", "43"], listed.Value!.Issues.Select(i => i.Number));
        Assert.True(listed.Value.HasMore);
        Assert.Equal("https://dev.azure.com/contoso/proj/_workitems/edit/42", listed.Value.Issues[0].Url);
        Assert.Equal(2, listed.Value.Issues[0].CommentCount);
        var wiql = JsonDocument.Parse(handler.Bodies.First().Body).RootElement.GetProperty("query").GetString()!;
        Assert.Contains("[System.TeamProject] = 'proj'", wiql);
        Assert.Contains("[System.WorkItemType] IN ('User Story', 'Bug')", wiql);
        Assert.Contains("[System.State] NOT IN ('Closed', 'Done', 'Removed', 'Completed')", wiql);
        Assert.Contains("[System.Tags] CONTAINS 'ui'", wiql);
        Assert.Contains("[System.Title] CONTAINS 'export'", wiql);
    }

    [Theory]
    [InlineData("https://ado.test/tfs/CollA")]
    [InlineData("https://ado.test/tfs")]
    public async Task What_an_Azure_DevOps_server_lists_can_be_read_and_nothing_outside_that_collection(string providerUrl)
    {
        var handler = Existing()
            .Map(u => u.Contains("/_apis/wit/wiql?", StringComparison.Ordinal), () => """{"workItems":[{"id":42}]}""")
            .Map(u => u.Contains("/_apis/wit/workitemsbatch?", StringComparison.Ordinal), () => """{"value":[{"id":42,"fields":{"System.Title":"First","System.State":"Active"}}]}""")
            .Map(u => u.Contains("/comments?", StringComparison.Ordinal), () => """{"comments":[]}""");
        var tracker = Tracker(handler, "AzureDevOps", providerUrl, "https://ado.test/tfs/CollB/P/_git/main-repo");
        var ct = TestContext.Current.CancellationToken;

        var listed = await tracker.ListAsync(_repositoryId, null, new RemoteIssueQuery("open", [], null, 1, 30), ct: ct);
        var url = Assert.Single(listed.Value!.Issues).Url;
        var read = await tracker.GetAsync(_repositoryId, url, IssueReach.Repository, _repositoryId, ct);
        var placeholders = await tracker.DescribeAsync(_repositoryId, url);
        // Another collection, and ways of passing one off as the repository's.
        string[] outside = ["CollC/P", "CollA/CollB/P", "CollC/CollB/P", "CollB/x/CollB/P"];
        var refused = new List<string?>();
        foreach (var path in outside)
            refused.Add((await tracker.GetAsync(_repositoryId, $"https://ado.test/tfs/{path}/_workitems/edit/42", IssueReach.Repository, ct: ct)).Error);

        Assert.Equal("https://ado.test/tfs/CollB/P/_workitems/edit/42", url);
        Assert.Null(read.Error);
        Assert.Equal("#42", placeholders!.Ref);
        Assert.All(refused, error => Assert.Contains("is not on a provider of main-repo", error));
        Assert.All(handler.Urls, u => Assert.StartsWith("https://ado.test/tfs/CollB/P/_apis/", u));
    }

    [Fact]
    public async Task Azure_DevOps_posts_a_comment_as_escaped_html_and_names_the_work_item_page()
    {
        var handler = Existing(new RoutingHttpHandler()).MapMethod(HttpMethod.Post, u => u.Contains("/_apis/wit/workItems/42/comments?", StringComparison.Ordinal), () => """{"id":9}""");
        var tracker = Tracker(handler, "AzureDevOps", "https://dev.azure.com", "https://dev.azure.com/contoso/proj/_git/main-repo");

        var posted = await tracker.CommentAsync(_repositoryId, "https://dev.azure.com/contoso/proj/_workitems/edit/42", "Line one\n<script>x</script>", TestContext.Current.CancellationToken);

        Assert.True(posted.Ok);
        Assert.Equal("https://dev.azure.com/contoso/proj/_workitems/edit/42", posted.Url);
        var text = JsonDocument.Parse(Assert.Single(handler.Bodies).Body).RootElement.GetProperty("text").GetString();
        Assert.Equal("Line one<br>&lt;script&gt;x&lt;/script&gt;", text);
    }

    // ---- paging, pull requests, other work item types, sign-in pages ----

    private static HttpResponseMessage Page(string json, bool next)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        if (next) response.Headers.TryAddWithoutValidation("Link", "<https://forge.test/next>; rel=\"next\", <https://forge.test/last>; rel=\"last\"");
        return response;
    }

    private static string CommentsJson(int from, int count)
        => "[" + string.Join(",", Enumerable.Range(from, count).Select(i => $"{{\"id\":{i},\"body\":\"c{i}\",\"user\":{{\"login\":\"bob\"}}}}")) + "]";

    [Fact]
    public async Task A_forge_that_serves_fewer_comments_than_asked_for_is_followed_page_by_page_to_the_last_one()
    {
        var handler = Existing(new RoutingHttpHandler())
            .MapUrl(u => u.Contains("/issues/12/comments?", StringComparison.Ordinal) && u.EndsWith("page=1", StringComparison.Ordinal), _ => Page(CommentsJson(1, 50), next: true))
            .MapUrl(u => u.Contains("/issues/12/comments?", StringComparison.Ordinal) && u.EndsWith("page=2", StringComparison.Ordinal), _ => Page(CommentsJson(51, 7), next: false));
        var tracker = Tracker(handler, "Forgejo", "https://forge.test", "https://forge.test/o/main-repo.git");

        var read = await tracker.GetAsync(_repositoryId, "https://forge.test/o/tracker/issues/12", IssueReach.Repository, ct: TestContext.Current.CancellationToken);

        Assert.Equal(57, read.Value!.Comments.Count);
        Assert.Equal("c57", read.Value.Comments[^1].Body);
    }

    [Fact]
    public async Task Comments_that_cannot_be_read_to_the_end_are_a_failure_not_a_short_list()
    {
        var handler = Existing(new RoutingHttpHandler())
            .MapUrl(u => u.Contains("/issues/12/comments?", StringComparison.Ordinal), _ => Page(CommentsJson(1, 50), next: true));
        var tracker = Tracker(handler, "Forgejo", "https://forge.test", "https://forge.test/o/main-repo.git");

        var read = await tracker.GetAsync(_repositoryId, "https://forge.test/o/tracker/issues/12", IssueReach.Repository, ct: TestContext.Current.CancellationToken);

        Assert.False(read.Ok);
        Assert.Contains("comments could not be read", read.Error);
    }

    [Fact]
    public async Task Whether_another_page_of_issues_follows_comes_from_the_forge_not_from_the_page_size()
    {
        var handler = new RoutingHttpHandler()
            .MapUrl(u => u.Contains("/repos/o/main-repo/issues?", StringComparison.Ordinal),
                _ => Page("""[{"number":5,"title":"B","state":"open","html_url":"https://forge.test/o/main-repo/issues/5","labels":[]}]""", next: true));
        var tracker = Tracker(handler, "Forgejo", "https://forge.test", "https://forge.test/o/main-repo.git");

        var listed = await tracker.ListAsync(_repositoryId, null, new RemoteIssueQuery("open", [], null, 1, 100), ct: TestContext.Current.CancellationToken);

        Assert.True(listed.Value!.HasMore);
    }

    [Theory]
    [InlineData("GitHub", "https://github.com", "https://github.com/o/main-repo.git", "https://github.com/o/tracker/issues/12")]
    [InlineData("Forgejo", "https://forge.test", "https://forge.test/o/main-repo.git", "https://forge.test/o/tracker/issues/12")]
    public async Task A_pull_request_under_an_issue_address_is_not_linked_and_gets_no_comment(string type, string providerUrl, string cloneUrl, string pasted)
    {
        var handler = new RoutingHttpHandler()
            .Map(u => u.EndsWith("/issues/12", StringComparison.Ordinal), () => """{"number":12,"state":"open","pull_request":{"url":"x"}}""");
        var tracker = Tracker(handler, type, providerUrl, cloneUrl);

        var check = await tracker.CheckUrlAsync(_repositoryId, pasted, IssueReach.Repository, TestContext.Current.CancellationToken);
        var posted = await tracker.CommentAsync(_repositoryId, pasted, "hi", TestContext.Current.CancellationToken);

        Assert.Null(check.Url);
        Assert.Equal("That is a pull request, not an issue.", check.Error);
        Assert.False(posted.Ok);
        Assert.DoesNotContain(handler.Calls, c => c.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task An_issue_that_does_not_exist_is_not_linked()
    {
        var tracker = Tracker(new RoutingHttpHandler().MapUrl(_ => true, _ => new HttpResponseMessage(HttpStatusCode.NotFound)),
            "GitHub", "https://github.com", "https://github.com/o/main-repo.git");

        var check = await tracker.CheckUrlAsync(_repositoryId, "https://github.com/o/tracker/issues/12", IssueReach.Repository, TestContext.Current.CancellationToken);

        Assert.Null(check.Url);
        Assert.Contains("not found", check.Error);
    }

    [Fact]
    public async Task Azure_DevOps_work_items_that_are_not_user_stories_or_bugs_are_not_linked_read_or_commented_on()
    {
        var task = AzureWorkItem.Replace("User Story", "Task", StringComparison.Ordinal);
        var handler = new RoutingHttpHandler().Map(u => u.Contains("/_apis/wit/workItems/42", StringComparison.Ordinal), () => task);
        var tracker = Tracker(handler, "AzureDevOps", "https://dev.azure.com", "https://dev.azure.com/contoso/proj/_git/main-repo");
        const string url = "https://dev.azure.com/contoso/proj/_workitems/edit/42";

        var check = await tracker.CheckUrlAsync(_repositoryId, url, IssueReach.Repository, TestContext.Current.CancellationToken);
        var read = await tracker.GetAsync(_repositoryId, url, IssueReach.Repository, ct: TestContext.Current.CancellationToken);
        var posted = await tracker.CommentAsync(_repositoryId, url, "hi", TestContext.Current.CancellationToken);

        Assert.Equal("That work item is not a User Story or a Bug.", check.Error);
        Assert.False(read.Ok);
        Assert.False(posted.Ok);
        Assert.DoesNotContain(handler.Calls, c => c.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Azure_DevOps_answering_a_rejected_token_with_its_sign_in_page_is_not_a_posted_comment()
    {
        var handler = Existing(new RoutingHttpHandler())
            .MapUrl(u => u.Contains("/comments?", StringComparison.Ordinal),
                _ => new HttpResponseMessage(HttpStatusCode.NonAuthoritativeInformation) { Content = new StringContent("<html>Sign in</html>") },
                HttpMethod.Post);
        var tracker = Tracker(handler, "AzureDevOps", "https://dev.azure.com", "https://dev.azure.com/contoso/proj/_git/main-repo");

        var posted = await tracker.CommentAsync(_repositoryId, "https://dev.azure.com/contoso/proj/_workitems/edit/42", "hi", TestContext.Current.CancellationToken);

        Assert.False(posted.Ok);
        Assert.Contains("HTTP 203", posted.Message);
    }

    [Fact]
    public async Task Azure_DevOps_rows_without_a_readable_id_are_left_out_instead_of_failing_the_list()
    {
        var handler = new RoutingHttpHandler()
            .Map(u => u.Contains("/_apis/wit/wiql?", StringComparison.Ordinal), () => """{"workItems":[{"id":42},{"url":"x"},{"id":"n"}]}""")
            .Map(u => u.Contains("/_apis/wit/workitemsbatch?", StringComparison.Ordinal), () => """
                {"value":[{"fields":{"System.Title":"No id"}},{"id":42,"fields":{"System.Title":"First","System.State":"Active"}}]}
                """);
        var tracker = Tracker(handler, "AzureDevOps", "https://dev.azure.com", "https://dev.azure.com/contoso/proj/_git/main-repo");

        var listed = await tracker.ListAsync(_repositoryId, null, new RemoteIssueQuery("open", [], null, 1, 30), ct: TestContext.Current.CancellationToken);

        Assert.Equal("42", Assert.Single(listed.Value!.Issues).Number);
    }

    // ---- the work item's {{WorkItem.Issue*}} placeholders, from what is stored ----

    public static TheoryData<string, string, string, string, string, string, string> Described => new()
    {
        { "GitHub", "https://github.com", "https://github.com/o/main-repo.git", "https://github.com/o/main-repo/issues/12", "https://github.com/o/main-repo/issues/12", "12", "#12" },
        { "GitHub", "https://github.com", "https://github.com/o/main-repo.git", "https://github.com/O/Main-Repo/issues/12", "https://github.com/O/Main-Repo/issues/12", "12", "#12" },
        { "GitHub", "https://github.com", "https://github.com/o/main-repo.git", "https://github.com/other/tracker/issues/12", "https://github.com/other/tracker/issues/12", "12", "other/tracker#12" },
        { "Forgejo", "https://forge.test", "https://forge.test/o/main-repo.git", "https://forge.test/o/main-repo/issues/7", "https://forge.test/o/main-repo/issues/7", "7", "#7" },
        { "Forgejo", "https://forge.test", "https://forge.test/o/main-repo.git", "https://forge.test/o/tracker/issues/7", "https://forge.test/o/tracker/issues/7", "7", "o/tracker#7" },
        { "AzureDevOps", "https://dev.azure.com", "https://dev.azure.com/contoso/proj/_git/main-repo", "https://dev.azure.com/contoso/proj/_workitems/edit/345", "https://dev.azure.com/contoso/proj/_workitems/edit/345", "345", "#345" },
        { "AzureDevOps", "https://dev.azure.com", "https://dev.azure.com/contoso/proj/_git/main-repo", "https://dev.azure.com/contoso/other/_workitems/edit/345", "https://dev.azure.com/contoso/other/_workitems/edit/345", "345", "#345" },
    };

    [Theory]
    [MemberData(nameof(Described))]
    public async Task A_stored_link_describes_its_url_number_and_mention_without_calling_the_provider(
        string type, string providerUrl, string cloneUrl, string stored, string url, string number, string reference)
    {
        var handler = new RoutingHttpHandler();
        var tracker = Tracker(handler, type, providerUrl, cloneUrl);

        var described = await tracker.DescribeAsync(_repositoryId, stored);

        Assert.Equal(new IssuePlaceholders(url, number, reference), described);
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task A_work_item_without_a_link_has_no_description()
    {
        var tracker = Tracker(new RoutingHttpHandler(), "GitHub", "https://github.com", "https://github.com/o/main-repo.git");

        Assert.Null(await tracker.DescribeAsync(_repositoryId, null));
        Assert.Null(await tracker.DescribeAsync(_repositoryId, "  "));
    }

    [Theory]
    [InlineData("https://dev.azure.com/contoso/proj/_workitems/edit/345", "345")]
    [InlineData("https://jira.test/browse/ABC-1", "")]
    public async Task An_issue_that_is_not_on_the_codes_provider_is_mentioned_by_its_full_address(string stored, string number)
    {
        var tracker = Tracker(new RoutingHttpHandler(), "GitHub", "https://github.com", "https://github.com/o/main-repo.git");
        AddProvider("Backlog", "AzureDevOps", "https://dev.azure.com");

        var described = await tracker.DescribeAsync(_repositoryId, stored);

        Assert.Equal(new IssuePlaceholders(stored, number, stored), described);
    }
}
