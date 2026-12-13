using System.ComponentModel.DataAnnotations;
using ILD.Data.Entities;

namespace ILD.Data.DTOs;

/// <summary>
/// Request body for <c>PUT /api/v1/agent/global-variables/{name}</c>: the whole new
/// value for a global variable, which a name no variable has creates. Under Allow it is
/// written; under Ask it is a request a human approves or rejects.
/// </summary>
public class AgentGlobalVariableRequest
{
    /// <summary>Taken from the route.</summary>
    public string? Name { get; set; }

    /// <summary>The complete new text; empty is a value too.</summary>
    public string? Value { get; set; }

    /// <summary>Why the agent changes it, shown to the human deciding.</summary>
    [StringLength(Request.MaxRationaleLength)]
    public string? Rationale { get; set; }
}
