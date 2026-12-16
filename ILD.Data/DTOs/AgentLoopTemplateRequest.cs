using System.ComponentModel.DataAnnotations;
using ILD.Data.Entities;

namespace ILD.Data.DTOs;

/// <summary>
/// Request body for <c>PUT /api/v1/agent/loop-templates/{nameOrId}</c>: a whole
/// new <c>ild-loop-template/v2</c> document for a saved loop template, or an
/// Edit List to make one from, against the version the agent read. Under Allow it is saved as the next version;
/// under Ask it is a request a human saves or rejects.
/// </summary>
public class AgentLoopTemplateRequest
{
    /// <summary>The template's id, or else its exact name, as get_loop_template takes it. Taken from the route.</summary>
    public string? NameOrId { get; set; }

    /// <summary>The version the document was read from; it must be the latest.</summary>
    public int? BaseVersion { get; set; }

    /// <summary>The complete new document, as JSON text. Exclusive with <see cref="Edits"/>.</summary>
    public string? Document { get; set; }

    /// <summary>An Edit List to apply to the latest version instead of a whole document.</summary>
    public List<LoopTemplateEdit?>? Edits { get; set; }

    /// <summary>Why the agent changes it, shown to the human deciding.</summary>
    [StringLength(Request.MaxRationaleLength)]
    public string? Rationale { get; set; }
}
