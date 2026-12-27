namespace ILD.Data.Entities;

/// <summary>
/// A row kept by work item number. Item numbers overlap between WorkItem Servers, so it names the server its item is
/// on. Null: that server is not known, and the row counts whichever is in use.
/// </summary>
public interface IOfWorkItemServer
{
    Guid? ServerId { get; set; }
}

/// <summary>A row beside the runs that gets its server when it is first saved.</summary>
public interface IWorkItemRecord : IOfWorkItemServer
{
    /// <summary>False for a row of a mixed table that concerns no work item; it names no server.</summary>
    bool IsAboutAnItem => true;

    /// <summary>The run the row was made for, whose server it takes; null takes the server in use.</summary>
    Guid? MadeForRun => null;
}
