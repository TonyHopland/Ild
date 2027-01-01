namespace ILD.Core.Services.RunHosts;

/// <summary>
/// The environment variable an agent terminal's CLI, or a command with <see cref="RunCommand.MarkProcesses"/>, is started with and
/// everything it starts inherits, so ending it finds them all, those in sessions or process groups of their own and those whose
/// parent has gone included. One look can miss a process that is just starting, whose environment cannot be read for about a
/// millisecond, so none are left only when two looks in a row find none.
/// </summary>
public static class ProcessMark
{
    public const string Variable = "ILD_PROCESS_MARK";

    /// <summary>What every process of a check's preview copy is started with: the check execution, so it is found after a restart too.</summary>
    public const string PreviewCopyVariable = "ILD_PREVIEW_COPY";
}
