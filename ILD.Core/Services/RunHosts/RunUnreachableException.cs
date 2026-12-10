namespace ILD.Core.Services.RunHosts;

/// <summary>A command could not be run in a run's or chat's container: the container could not be reached, or the path is not in one.</summary>
public sealed class RunUnreachableException(string message, Exception? inner = null) : InvalidOperationException(message, inner);
