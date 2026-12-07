namespace ILD.Data.Entities;

/// <summary>The values of <see cref="ChatMessage.Role"/>.</summary>
public static class ChatMessageRole
{
    public const string User = "user";
    public const string Assistant = "assistant";

    /// <summary>A system event that started a turn (ADR-0043): a followed work item parked, completed or failed.</summary>
    public const string Event = "event";
}
