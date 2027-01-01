using System.Text.Json;
using System.Text.Json.Serialization;

namespace ILD.Data.Entities;

/// <summary>The payload of each kind of request, and what a kind snapshots, as they are stored (ADR-0048).</summary>
public static class RequestPayloads
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public sealed record IssueComment(string IssueUrl, string Body)
    {
        public string ToJson() => JsonSerializer.Serialize(this, Json);
        public static IssueComment Read(string json) => JsonSerializer.Deserialize<IssueComment>(json, Json)!;
    }

    /// <summary>
    /// One queued pull-request write: what the PR node sends once the request is approved. <paramref name="HeldBy"/> says
    /// why it was held (<see cref="PrCommentHeldBy"/>); a request from before it was recorded has none.
    /// </summary>
    public sealed record PrComment(Guid RunId, string WriteId, string Kind, string? Target, string? Body, string? HeldBy = null)
    {
        public string ToJson() => JsonSerializer.Serialize(this, Json);
        public static PrComment Read(string json) => JsonSerializer.Deserialize<PrComment>(json, Json)!;
    }

    /// <summary>Why a pull-request write waits for a person.</summary>
    public static class PrCommentHeldBy
    {
        /// <summary>The work item's Comment on PR switch is Ask; switching it to Allow releases the write.</summary>
        public const string Switch = "switch";

        /// <summary>The actor that queued it has to ask first, whatever the switch says; only a person's approval releases it.</summary>
        public const string AskFirst = "askFirst";
    }

    public sealed record Merge(string PrUrl, string? HeadSha, bool DeleteBranch)
    {
        public string ToJson() => JsonSerializer.Serialize(this, Json);
        public static Merge Read(string json) => JsonSerializer.Deserialize<Merge>(json, Json)!;
    }

    /// <summary>The pull request's head commit when the merge was asked for.</summary>
    public sealed record MergeSnapshot(string? HeadSha)
    {
        public string ToJson() => JsonSerializer.Serialize(this, Json);

        /// <summary>The head a snapshot names.</summary>
        public static string? HeadOf(string? snapshot)
            => snapshot is null ? null : JsonSerializer.Deserialize<MergeSnapshot>(snapshot, Json)?.HeadSha;
    }

    public sealed record OpenPr(Guid RunId, string Branch, string Target, string Title, string Body)
    {
        /// <summary>Most a pull request's title may be: a work item title's limit, which the title came from.</summary>
        public const int MaxTitleLength = 512;

        /// <summary>Most a pull request's description may be: the forge's limit.</summary>
        public const int MaxBodyLength = 65536;

        public string ToJson() => JsonSerializer.Serialize(this, Json);
        public static OpenPr Read(string json) => JsonSerializer.Deserialize<OpenPr>(json, Json)!;
    }

    /// <summary>The answer to the question one visit (<paramref name="RunNodeId"/>) of the run's Human or PR node asks.</summary>
    public sealed record AnswerRun(Guid RunId, Guid RunNodeId, string Output, string Text, string Rationale)
    {
        public string ToJson() => JsonSerializer.Serialize(this, Json);
        public static AnswerRun Read(string json) => JsonSerializer.Deserialize<AnswerRun>(json, Json)!;
    }

    /// <summary>A work item to create into the Backlog, as the actor asked for it.</summary>
    public sealed record CreateWorkItem(
        string Title,
        string Description,
        Guid RepositoryId,
        List<string>? Tags,
        List<string>? Dependencies,
        string? BranchNameOverride,
        string? BaseBranchOverride,
        string? IssueUrl)
    {
        public string ToJson() => JsonSerializer.Serialize(this, Json);
        public static CreateWorkItem Read(string json) => JsonSerializer.Deserialize<CreateWorkItem>(json, Json)!;
    }

    public static class ControlRunActions
    {
        public const string Start = "start";
        public const string Queue = "queue";
        public const string Reorder = "reorder";
        public const string Pause = "pause";
        public const string Resume = "resume";
        public const string Stop = "stop";
    }

    /// <summary>One act on the work item's run: <paramref name="RunId"/> for pause, resume and stop, the neighbours for a reorder.</summary>
    public sealed record ControlRun(string Action, Guid? RunId, string? AboveId, string? BelowId)
    {
        public string ToJson() => JsonSerializer.Serialize(this, Json);
        public static ControlRun Read(string json) => JsonSerializer.Deserialize<ControlRun>(json, Json)!;
    }

    /// <summary>The whole new value of a variable; a name no variable has asks to create it.</summary>
    public sealed record GlobalVariable(string Name, string Value, string Rationale)
    {
        public string ToJson() => JsonSerializer.Serialize(this, Json);
        public static GlobalVariable Read(string json) => JsonSerializer.Deserialize<GlobalVariable>(json, Json)!;
    }

    /// <summary>The variable when it was asked about: <paramref name="UpdatedAt"/> is what approving compares, so a write made since is never overwritten.</summary>
    public sealed record GlobalVariableSnapshot(bool Exists, string? Value, DateTime? UpdatedAt)
    {
        public string ToJson() => JsonSerializer.Serialize(this, Json);
        public static GlobalVariableSnapshot Read(string json) => JsonSerializer.Deserialize<GlobalVariableSnapshot>(json, Json)!;
    }

    /// <summary>The whole proposed <c>ild-loop-template/v2</c> document, made against <paramref name="BaseVersion"/>, with the Edit List it was made from (null for a whole document).</summary>
    public sealed record LoopTemplate(Guid LoopTemplateId, int BaseVersion, string Document, JsonElement? Edits, string Rationale)
    {
        public string ToJson() => JsonSerializer.Serialize(this, Json);
        public static LoopTemplate Read(string json) => JsonSerializer.Deserialize<LoopTemplate>(json, Json)!;
    }

    /// <summary>The version of the template the request was made against.</summary>
    public sealed record LoopTemplateSnapshot(int Version)
    {
        public string ToJson() => JsonSerializer.Serialize(this, Json);
        public static LoopTemplateSnapshot Read(string json) => JsonSerializer.Deserialize<LoopTemplateSnapshot>(json, Json)!;
    }

    /// <summary>
    /// The edit of a work item: a null member is not part of it, a blank branch override clears it and a blank link removes it.
    /// </summary>
    public sealed record WorkItemEdit(
        string? Title,
        string? Description,
        List<string>? Tags,
        string? BranchNameOverride,
        string? BaseBranchOverride,
        string? LinkedIssueUrl,
        List<string>? AddDependencies,
        List<string>? RemoveDependencies,
        string? Rationale)
    {
        public string ToJson() => JsonSerializer.Serialize(this, Json);
        public static WorkItemEdit Read(string json) => JsonSerializer.Deserialize<WorkItemEdit>(json, Json)!;

        public bool ChangesDependencies => AddDependencies is { Count: > 0 } || RemoveDependencies is { Count: > 0 };
    }

    /// <summary>The item's five fields and link when it was asked about, and its dependency set when the edit changes it: what approving compares.</summary>
    public sealed record WorkItemEditSnapshot(
        string? Title,
        string? Description,
        List<string> Tags,
        string? BranchNameOverride,
        string? BaseBranchOverride,
        string? LinkedIssueUrl,
        List<string>? Dependencies)
    {
        public string ToJson() => JsonSerializer.Serialize(this, Json);
        public static WorkItemEditSnapshot Read(string json) => JsonSerializer.Deserialize<WorkItemEditSnapshot>(json, Json)!;
    }

    public sealed record WorkItemDelete(string? Rationale)
    {
        public string ToJson() => JsonSerializer.Serialize(this, Json);
        public static WorkItemDelete Read(string json) => JsonSerializer.Deserialize<WorkItemDelete>(json, Json)!;
    }

    /// <summary>What the item was called and where it stood when its deletion was asked for, shown once the item is gone.</summary>
    public sealed record WorkItemDeleteSnapshot(string Title, string Status)
    {
        public string ToJson() => JsonSerializer.Serialize(this, Json);
        public static WorkItemDeleteSnapshot Read(string json) => JsonSerializer.Deserialize<WorkItemDeleteSnapshot>(json, Json)!;
    }
}
