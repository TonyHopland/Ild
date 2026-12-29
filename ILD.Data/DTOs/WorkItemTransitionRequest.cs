using System.ComponentModel.DataAnnotations;

namespace ILD.Data.DTOs;

public class WorkItemTransitionRequest
{
    [Required]
    public string TargetStatus { get; set; } = string.Empty;

    /// <summary>The run the person agreed to abandon with this move.</summary>
    public Guid? ConfirmRunId { get; set; }

    /// <summary>The person agreed to start past the repository's parallelism limit.</summary>
    public bool ConfirmRepositoryLimit { get; set; }
}
