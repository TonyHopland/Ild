namespace ILD.Data.DTOs;

public class LinkIssueRequest
{
    /// <summary>The issue's address; empty removes the link.</summary>
    public string? IssueUrl { get; set; }
}
