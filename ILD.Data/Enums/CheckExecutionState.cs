namespace ILD.Data.Enums;

/// <summary>Where one execution of a check is. Passed, Failed and Cancelled are final.</summary>
public enum CheckExecutionState
{
    Queued,
    Running,
    Passed,
    Failed,
    Cancelled,
}
