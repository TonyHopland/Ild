using System.Reflection;
using ILD.Core.Services.Remote;
using ILD.WorkItemServer.Dtos;

namespace ILD.Tests.RepositoryRules;

/// <summary>
/// The WorkItem Server API is a contract an external tracker has to be able to carry (ADR-0025), so its shape is
/// closed: what is Ild's own about an item goes in the versioned Ild block (ADR-0049), and what belongs to a
/// session (runs, chats, follows, requests) stays on the ILD instance, keyed by work item id.
/// </summary>
public sealed class WorkItemServerContractRuleTests
{
    private const string Rule =
        "The WorkItem Server contract changed outside the Ild block. An Ild-specific fact about an item goes in IldBlockDto (add it "
        + "there and raise RemoteIldBlock.CurrentVersion); a fact about a run, chat or request stays in ILD.Data, keyed by work item id. "
        + "Only what GitHub Issues and Azure DevOps could hold natively may be added here, with an ADR amending ADR-0025:";

    private static readonly Dictionary<Type, string> Contract = new()
    {
        [typeof(WorkItemDto)] = "Id Title Description CreatedBy CreatedAt UpdatedAt Priority Status Tags Dependencies PullRequests Attachments HumanFeedbackActions CreatedByLoopRunId CreatedByChatSessionId CreatedByExternalGrantId RepositoryId AiProviderOverride AiProviderOverrideId BranchNameOverride BaseBranchOverride LinkedIssueUrl Ild",
        [typeof(CreateWorkItemRequest)] = "Title Description CreatedBy Tags Dependencies ForceStatus CreatedByLoopRunId CreatedByChatSessionId CreatedByExternalGrantId RepositoryId BranchNameOverride BaseBranchOverride LinkedIssueUrl Ild",
        [typeof(UpdateWorkItemRequest)] = "Title Description Tags Priority BranchNameOverride BaseBranchOverride LinkedIssueUrl Ild ExpectedIld ExpectNoIld Expected Reason AddDependencies RemoveDependencies RepositoryId AiProviderOverride AiProviderOverrideId",
        [typeof(WorkItemHistoryEntryDto)] = "SaveId Timestamp Kind Username ActorKind ActorDetail ActorWorkItemId Field OldValue NewValue Reason",
        [typeof(TransitionRequest)] = "TargetStatus Actions Reason",
    };

    /// <summary>The Ild block's permissions as each version of the block defines them. A new version is a new line.</summary>
    private static readonly Dictionary<int, string> IldBlock = new()
    {
        [2] = "OpenPr Merge PrComments IssueComments CreateWorkItems",
    };

    private static string[] Fields(Type type) => [.. type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name)];

    [Fact]
    public void The_contract_has_no_field_outside_the_ild_block_that_a_tracker_could_not_hold()
        => RepositoryFiles.AssertNone(Contract.SelectMany(known => Fields(known.Key)
            .Except(known.Value.Split(' ')).Select(field => $"{known.Key.Name}.{field}")), Rule);

    [Fact]
    public void The_routes_are_the_ones_a_tracker_adapter_implements()
    {
        var actions = typeof(WorkItemDto).Assembly.GetTypes().Where(t => t.IsSubclassOf(typeof(Microsoft.AspNetCore.Mvc.ControllerBase)))
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .SelectMany(m => m.GetCustomAttributes<Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute>()
                    .SelectMany(a => a.HttpMethods.Select(verb => $"{verb} {t.GetCustomAttribute<Microsoft.AspNetCore.Mvc.RouteAttribute>()?.Template}/{a.Template}".TrimEnd('/')))));

        RepositoryFiles.AssertNone(actions.Except(Routes), Rule);
    }

    private static readonly string[] Routes =
    [
        "GET workitems",
        "POST workitems",
        "GET workitems/poll",
        "GET workitems/brief",
        "GET workitems/{id}",
        "PUT workitems/{id}",
        "DELETE workitems/{id}",
        "POST workitems/{id}/transition",
        "POST workitems/{id}/reorder",
        "GET workitems/{id}/history",
        "GET workitems/{id}/dependents",
        "GET workitems/{id}/dependencies",
        "POST workitems/{id}/dependencies",
        "DELETE workitems/{id}/dependencies/{depId}",
        "POST workitems/{id}/pull-requests",
        "GET workitems/{id}/attachments",
        "POST workitems/{id}/attachments",
        "GET workitems/{id}/attachments/{attachmentId:guid}",
        "DELETE workitems/{id}/attachments/{attachmentId:guid}",
        "POST workitems/ild/defaults",
        // Outside the contract (docs/api.md): the server's own backup, and a temporary handover.
        "GET maintenance/backup",
        "POST maintenance/backup/export",
        "POST maintenance/backup/import",
        "GET handover/edit-requests",
        "POST handover/edit-requests/ack",
    ];

    [Fact]
    public void The_ild_block_gets_a_new_version_with_every_new_field()
    {
        Assert.True(IldBlock.TryGetValue(RemoteIldBlock.CurrentVersion, out var fields),
            $"Add version {RemoteIldBlock.CurrentVersion} of the Ild block and its fields to this test.");
        string[] sides = [string.Join(' ', Fields(typeof(WorkItemPermissionsDto)).Except(["Extra"])), string.Join(' ', Fields(typeof(RemoteWorkItemPermissions)).Except(["Extra"]))];

        Assert.All(sides, side => Assert.True(side == fields,
            $"The Ild block's permissions are \"{side}\" but version {RemoteIldBlock.CurrentVersion} is \"{fields}\": raise RemoteIldBlock.CurrentVersion."));
        // Readers ignore keys they do not know and writers keep them.
        Assert.All([typeof(IldBlockDto), typeof(WorkItemPermissionsDto), typeof(RemoteIldBlock), typeof(RemoteWorkItemPermissions)],
            type => Assert.NotNull(type.GetProperty("Extra")?.GetCustomAttribute<System.Text.Json.Serialization.JsonExtensionDataAttribute>()));
    }
}
