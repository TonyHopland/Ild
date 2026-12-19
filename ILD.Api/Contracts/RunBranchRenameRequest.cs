namespace ILD.Api.Contracts;

/// <summary>The branch a live run is to take, until it is pushed. Blank asks for the generated name.</summary>
public sealed class RunBranchRenameRequest
{
    public string? BranchName { get; set; }
}
