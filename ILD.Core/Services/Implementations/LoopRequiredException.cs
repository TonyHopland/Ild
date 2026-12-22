namespace ILD.Core.Services.Implementations;

/// <summary>
/// A work item was not queued or started because none of its tags names a loop.
/// Nothing was written. The message is for the person or agent who asked.
/// </summary>
public sealed class LoopRequiredException : InvalidOperationException
{
    public const string Text = "Pick a loop first: edit the work item and choose the loop that runs it.";

    public LoopRequiredException() : base(Text)
    {
    }
}
