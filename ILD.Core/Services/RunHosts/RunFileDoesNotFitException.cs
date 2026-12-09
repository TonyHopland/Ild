namespace ILD.Core.Services.RunHosts;

/// <summary>A file could not be written into the run because the run has no room for it; any other failure to write is a plain <see cref="IOException"/>.</summary>
public sealed class RunFileDoesNotFitException(string message) : IOException(message)
{
    private static readonly string[] SpaceErrors = ["No space left on device", "Disk quota exceeded", "File too large"];

    /// <summary>Whether what a failed write printed says the run had no room for the file.</summary>
    public static bool Matches(string stderr) => SpaceErrors.Any(text => stderr.Contains(text, StringComparison.OrdinalIgnoreCase));
}
