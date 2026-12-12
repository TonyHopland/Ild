namespace ILD.Data.Enums;

public enum IssueCommentProposalStatus
{
    Pending = 0,
    Approved = 1,
    Rejected = 2,

    /// <summary>
    /// The work item's link was removed or changed to another issue, or an
    /// approval's post was refused: nothing was sent.
    /// </summary>
    Stale = 3,

    /// <summary>Replaced by a newer proposal from the same source for the same work item. Nobody decided it.</summary>
    Superseded = 4,
}
