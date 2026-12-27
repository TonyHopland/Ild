namespace ILD.Core.Services;

/// <summary>A work item cannot name the chosen repository, because its address is missing or not its own.</summary>
public sealed class RepositoryAddressException(string message) : InvalidOperationException(message);
