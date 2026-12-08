namespace ILD.Data.Enums;

/// <summary>
/// Which work items a chat may fully control (ADR-0042). Reading is unchanged at every level.
/// The numbers are stored, so they never change meaning.
/// </summary>
public enum ChatControlLevel
{
    /// <summary>Create and propose: what a chat has always done. The default.</summary>
    CreateAndPropose = 1,

    /// <summary>Full control of the work items this chat created and the ones on its controlled list.</summary>
    OwnAndSelected = 2,

    /// <summary>Full control of every work item.</summary>
    All = 3,
}
