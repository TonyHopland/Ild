namespace ILD.Data.DTOs;

/// <summary>A Loop Editor save of an existing template.</summary>
public class LoopTemplateUpdateRequest : LoopTemplateCreateRequest
{
    /// <summary>
    /// The loop template request the saved loop was reviewed from (ADR-0048). The save
    /// approves it while it can still be, and is a plain save otherwise.
    /// </summary>
    public Guid? FromRequestId { get; set; }
}
