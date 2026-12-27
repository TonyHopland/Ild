namespace ILD.Core.Services.RunHosts;

/// <summary>A step's agent CLI cannot be had in its run or chat; the message is for the person.</summary>
public sealed class AgentUnavailableException(string message) : Exception(message);
