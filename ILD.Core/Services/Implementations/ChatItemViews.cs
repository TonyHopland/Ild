using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

/// <summary>What a chat's settings panel shows of the work items it lists: the controlled list and the followed items.</summary>
internal static class ChatItemViews
{
    public static async Task<IReadOnlyList<ChatControlledItemView>> ForAsync(IWorkItemManager? workItems, IReadOnlyList<string> ids, ILogger log)
    {
        var views = new List<ChatControlledItemView>(ids.Count);
        foreach (var id in ids)
        {
            try
            {
                var workItem = workItems is null ? null : await workItems.GetWorkItemAsync(id);
                views.Add(workItem is null && workItems is not null
                    ? new(id, null, null, Gone: true)
                    : new(id, workItem?.Title, workItem?.Status.ToString(), Gone: false));
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
            {
                // The work item server cannot be asked, or did not answer in time: the item is listed without what it is, not called gone.
                log.LogWarning(ex, "Could not read work item {WorkItemId}", id);
                views.Add(new(id, null, null, Gone: false));
            }
        }
        return views;
    }
}
