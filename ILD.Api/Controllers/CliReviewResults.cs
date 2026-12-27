using ILD.Core.Services.Implementations.CliConfigure;
using Microsoft.AspNetCore.Mvc;

namespace ILD.Api.Controllers;

/// <summary>What the providers' and the agents' review routes answer alike.</summary>
internal static class CliReviewResults
{
    public static IActionResult Show(CliReviewStore reviews, CliTarget target)
    {
        var review = reviews.Get(target, out var pending);
        return new OkObjectResult(new { pending, review = review?.View() });
    }

    public static IActionResult Discard(CliReviewStore reviews, CliTarget target, Guid reviewId)
    {
        reviews.Remove(target, reviewId);
        return new NoContentResult();
    }

    /// <summary>
    /// The changes of the review to save, or why they cannot be: <paramref name="now"/> and <paramref name="type"/> are
    /// what ILD holds today.
    /// </summary>
    public static (CliChanges? Changes, IActionResult? Refusal) ToSave(
        CliReviewStore reviews, CliTarget target, Guid reviewId, string type, SettingsAtOpen now)
    {
        if (reviews.Get(target, out _) is not { } review || review.Id != reviewId)
            return (null, new NotFoundObjectResult(new { error = "This review is no longer held. Open the CLI again." }));
        if (review.Changes is not { } changes)
            return (null, new ConflictObjectResult(new { error = review.Error }));
        if (!string.Equals(changes.ProviderType, type, StringComparison.OrdinalIgnoreCase))
            return (null, new ConflictObjectResult(new { error = $"These are settings of {changes.ProviderType}, and the provider is now {type}. Nothing was saved. Discard, then open the CLI again." }));
        var moved = review.Opened.ChangedSince(now, changes);
        return moved.Count == 0
            ? (changes, null)
            : (null, new ConflictObjectResult(new { error = $"Changed in ILD while the CLI was open: {string.Join(", ", moved)}. Nothing was saved. Discard, then open the CLI again." }));
    }
}
