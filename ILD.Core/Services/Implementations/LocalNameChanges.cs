using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

public sealed class LocalNameChanges(
    IWorkItemServerClient server, IWorkItemServerOptionsResolver options, ILocalNameBook nameBook, IWorkItemNotifier notifier,
    IWorkItemScheduler scheduler, BootstrapCredentials instance, ILogger<LocalNameChanges> log) : ILocalNameChanges
{
    public Task LoopRenamedAsync(string from, string to)
        => CarryAsync("loop", from, to, names => names.LoopsNamed(from), block => block.LoopName, (block, name) => block.LoopName = name);

    public Task AgentRenamedAsync(string from, string to)
        => CarryAsync("AI agent", from, to, names => names.AgentsNamed(from), block => block.AgentName, (block, name) => block.AgentName = name);

    public async Task AnnounceAsync()
    {
        try
        {
            await notifier.WorkItemBoardReorderedAsync(null);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Could not announce a changed loop or AI agent to the board");
        }
        scheduler.Pulse();
    }

    private async Task CarryAsync(
        string what, string from, string to, Func<LocalNames, IReadOnlyList<LocalName>> stillNamed,
        Func<RemoteIldBlock, string?> nameOf, Action<RemoteIldBlock, string> rename)
    {
        if (LocalNames.Same(from, to)) return;
        try
        {
            if (stillNamed(await nameBook.ReadAsync()).Count == 0)
            {
                var opts = await options.ResolveForRepositoryAsync(null);
                foreach (var item in await server.ListAsync(opts, status: null, tags: null))
                    await RenameInAsync(opts, item, what, from, to, nameOf, rename);
            }
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Could not carry the new name of the {What} {From}, now {To}, to its work items", what, from, to);
        }
        await AnnounceAsync();
    }

    private async Task RenameInAsync(
        WorkItemServerOptions opts, RemoteWorkItem item, string what, string from, string to,
        Func<RemoteIldBlock, string?> nameOf, Action<RemoteIldBlock, string> rename)
    {
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                if (item.Status == RemoteWorkItemStatus.Done || item.Ild is not { } stored || !LocalNames.Same(nameOf(stored), from)) return;
                var block = RemoteIldBlock.ToReplace(stored);
                rename(block, to.Trim());
                try
                {
                    await server.UpdateAsync(
                        opts, item.Id, new RemoteUpdateWorkItemRequest { Ild = block, ExpectedIld = stored },
                        WorkItemActor.System(instance.Username, $"{what} renamed"));
                    return;
                }
                catch (WorkItemIldConflictException) when (attempt < WorkItemNaming.MaxAttempts)
                {
                    if (await server.GetAsync(opts, item.Id) is not { } reread) return;
                    item = reread;
                }
            }
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Work item {WorkItemId} keeps the old name of the {What} {From}, now {To}", item.Id, what, from, to);
        }
    }
}
