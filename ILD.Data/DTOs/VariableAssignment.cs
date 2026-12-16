namespace ILD.Data.DTOs;

/// <summary>
/// One loop variable to write: its value, or with <paramref name="Append"/> the text to add on a new line after what the variable
/// holds (the variable is created with the text when it does not exist).
/// </summary>
public sealed record VariableAssignment(string Name, string Value, bool Append = false);
