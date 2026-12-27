using System.Text.Json;
using ILD.Api.Services;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace ILD.Tests;

/// <summary>What a list of requests costs the WorkItem Server and the template store: one read each, however long the list.</summary>
public sealed class RequestViewerTests : IDisposable
{
    private const string A = "11111111-1111-1111-1111-111111111111";
    private const string B = "22222222-2222-2222-2222-222222222222";

    private readonly TestDb _db = new();
    private readonly Mock<IWorkItemManager> _manager = new();
    private readonly Mock<ILoopTemplateStore> _templates = new();
    private IReadOnlyCollection<string>? _asked;

    public void Dispose() => _db.Dispose();

    private RequestViewer Viewer() => new(_db.Context, _templates.Object, _manager.Object, Microsoft.Extensions.Logging.Abstractions.NullLogger<RequestViewer>.Instance);

    private void Know(params string[] ids)
        => _manager.Setup(m => m.GetBriefsAsync(It.IsAny<IReadOnlyCollection<string>>()))
            .Callback<IReadOnlyCollection<string>>(asked => _asked = asked)
            .ReturnsAsync(ids.ToDictionary(id => id, id => new WorkItemBrief($"Title of {id}", Guid.Parse(A))));

    private static Request Edit(string workItemId, params string[] addDependencies) => new()
    {
        Id = Guid.NewGuid(),
        Kind = RequestKinds.WorkItemEdit,
        WorkItemId = workItemId,
        RequesterKind = RequesterKinds.Chat,
        RequesterId = Guid.NewGuid(),
        Payload = new RequestPayloads.WorkItemEdit(null, null, null, null, null, null, addDependencies.ToList(), null, null).ToJson(),
        CreatedAt = DateTime.UtcNow,
    };

    private static JsonElement Json(object view) => JsonSerializer.SerializeToElement(view);

    [Theory]
    [InlineData(1)]
    [InlineData(20)]
    public async Task The_work_item_server_is_asked_once_however_many_items_the_requests_concern(int items)
    {
        var requests = Enumerable.Range(0, items).Select(i => Edit($"WI-{i}", "WI-dep")).ToList();
        Know(requests.Select(r => r.WorkItemId!).Append("WI-dep").ToArray());

        var views = await Viewer().ViewAsync(requests, "ada", includeDocument: false, CancellationToken.None);

        Assert.Equal(items, views.Count);
        _manager.Verify(m => m.GetBriefsAsync(It.IsAny<IReadOnlyCollection<string>>()), Times.Once);
        _manager.Verify(m => m.GetWorkItemAsync(It.IsAny<string>()), Times.Never);
        Assert.Equal(items + 1, _asked!.Count);
    }

    [Fact]
    public async Task A_request_of_a_run_on_another_server_names_no_item_of_this_one()
    {
        var run = await TestRuns.SeedAsync(_db);
        await _db.Context.LoopRuns.Where(r => r.Id == run).ExecuteUpdateAsync(s => s.SetProperty(r => r.ServerId, Guid.NewGuid()), TestContext.Current.CancellationToken);
        await _db.Settings.UpsertAsync(LoopRun.ServerIdSetting, Guid.NewGuid().ToString(), TestContext.Current.CancellationToken);
        var request = new Request { Id = Guid.NewGuid(), Kind = RequestKinds.GlobalVariable, RequesterKind = RequesterKinds.Run, RequesterId = run, Payload = new RequestPayloads.GlobalVariable("n", "v", "why").ToJson() };
        Know();

        var requester = Json((await Viewer().ViewAsync([request], "ada", false, CancellationToken.None))[0]).GetProperty("requester");

        Assert.Equal((null, false, true),
            (requester.GetProperty("workItemId").GetString(), requester.GetProperty("linkable").GetBoolean(), requester.GetProperty("onAnotherServer").GetBoolean()));
    }

    [Fact]
    public async Task A_request_carries_its_work_items_current_title_and_dependencies_are_named_from_the_same_lookup()
    {
        Know("WI-1", "WI-dep");

        var view = Json((await Viewer().ViewAsync([Edit("WI-1", "WI-dep", "WI-gone")], "ada", false, CancellationToken.None))[0]);

        Assert.Equal("Title of WI-1", view.GetProperty("workItemTitle").GetString());
        Assert.Equal(Guid.Parse(A), view.GetProperty("repositoryId").GetGuid());
        var titles = view.GetProperty("details").GetProperty("dependencyTitles");
        Assert.Equal("Title of WI-dep", titles.GetProperty("WI-dep").GetString());
        Assert.Equal(JsonValueKind.Null, titles.GetProperty("WI-gone").ValueKind);
    }

    [Fact]
    public async Task An_item_that_cannot_be_read_still_leaves_its_requests_in_the_list_without_repository_and_title()
    {
        Know();

        var views = await Viewer().ViewAsync([Edit("WI-1"), Edit("WI-2")], "ada", false, CancellationToken.None);

        Assert.Equal(2, views.Count);
        var view = Json(views[0]);
        Assert.Equal(JsonValueKind.Null, view.GetProperty("repositoryId").ValueKind);
        Assert.Equal(JsonValueKind.Null, view.GetProperty("workItemTitle").ValueKind);
    }

    [Fact]
    public async Task A_work_item_server_that_cannot_be_reached_still_leaves_the_requests_in_the_list_without_repository_and_title()
    {
        _manager.Setup(m => m.GetBriefsAsync(It.IsAny<IReadOnlyCollection<string>>())).ThrowsAsync(new HttpRequestException("down"));

        var views = await Viewer().ViewAsync([Edit("WI-1", "WI-dep"), Edit("WI-2")], "ada", false, CancellationToken.None);

        Assert.Equal(2, views.Count);
        var view = Json(views[0]);
        Assert.Equal(JsonValueKind.Null, view.GetProperty("repositoryId").ValueKind);
        Assert.Equal(JsonValueKind.Null, view.GetProperty("workItemTitle").ValueKind);
        Assert.Equal(JsonValueKind.Null, view.GetProperty("details").GetProperty("dependencyTitles").GetProperty("WI-dep").ValueKind);
    }

    [Fact]
    public async Task Templates_versions_and_graphs_are_read_once_per_distinct_id_for_the_whole_list()
    {
        Know();
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "Dev Loop", Description = "", RecoveryPolicy = RecoveryPolicy.AutoResume };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 3 };
        var graph = new TemplateGraph(template, version,
            [new LoopNode { Id = Guid.Parse(A), NodeType = NodeType.Start, Label = "Start", Config = "{}" }], []);
        _templates.Setup(s => s.GetByIdAsync(template.Id)).ReturnsAsync(template);
        _templates.Setup(s => s.GetLatestVersionAsync(template.Id)).ReturnsAsync(version);
        _templates.Setup(s => s.GetVersionAsync(template.Id, 3)).ReturnsAsync(version);
        _templates.Setup(s => s.GetTemplateGraphByVersionIdAsync(version.Id)).ReturnsAsync(graph);
        var document = $$$"""{"$schema":"ild-loop-template/v2","name":"Renamed","description":"","recoveryPolicy":"AutoResume","nodes":[{"id":"{{{A}}}","type":"Start","label":"Start","config":{}}],"edges":[]}""";
        Request Proposal() => new()
        {
            Id = Guid.NewGuid(),
            Kind = RequestKinds.LoopTemplate,
            RequesterKind = RequesterKinds.Chat,
            RequesterId = Guid.NewGuid(),
            Payload = new RequestPayloads.LoopTemplate(template.Id, 3, document, null, "why").ToJson(),
            CreatedAt = DateTime.UtcNow,
        };

        var views = await Viewer().ViewAsync(Enumerable.Range(0, 5).Select(_ => Proposal()).ToList(), "ada", false, CancellationToken.None);

        Assert.All(views, v => Assert.True(Json(v).GetProperty("details").GetProperty("changes").GetProperty("NameChanged").GetBoolean()));
        _templates.Verify(s => s.GetByIdAsync(template.Id), Times.Once);
        _templates.Verify(s => s.GetLatestVersionAsync(template.Id), Times.Once);
        _templates.Verify(s => s.GetVersionAsync(template.Id, 3), Times.Once);
        _templates.Verify(s => s.GetTemplateGraphByVersionIdAsync(version.Id), Times.Once);
    }

    [Fact]
    public async Task A_template_that_no_longer_exists_loads_no_graph()
    {
        Know();
        var id = Guid.NewGuid();
        var request = new Request
        {
            Id = Guid.NewGuid(), Kind = RequestKinds.LoopTemplate, RequesterKind = RequesterKinds.Chat, RequesterId = Guid.NewGuid(),
            Payload = new RequestPayloads.LoopTemplate(id, 1, "{}", null, "why").ToJson(), CreatedAt = DateTime.UtcNow,
        };

        var view = Json((await Viewer().ViewAsync([request], "ada", false, CancellationToken.None))[0]);

        Assert.False(view.GetProperty("details").GetProperty("templateExists").GetBoolean());
        _templates.Verify(s => s.GetVersionAsync(It.IsAny<Guid>(), It.IsAny<int>()), Times.Never);
        _templates.Verify(s => s.GetTemplateGraphByVersionIdAsync(It.IsAny<Guid>()), Times.Never);
    }
}
