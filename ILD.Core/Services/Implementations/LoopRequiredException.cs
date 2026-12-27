namespace ILD.Core.Services.Implementations;

/// <summary>
/// A work item was not queued because it names no loop and none of its tags does.
/// Nothing was written. The message is for the person or agent who asked.
/// </summary>
public sealed class LoopRequiredException : InvalidOperationException
{
    public const string Text = "Pick a loop first: edit the work item and choose the loop that runs it.";

    public LoopRequiredException() : base(Text)
    {
    }
}
