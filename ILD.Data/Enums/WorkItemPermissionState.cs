namespace ILD.Data.Enums;

/// <summary>
/// Whether an act on a work item needs a person's approval (ADR-0047). Stored as
/// the strings <c>"ask"</c> and <c>"allow"</c>.
/// </summary>
public enum WorkItemPermissionState
{
    Ask = 0,
    Allow = 1,
}
