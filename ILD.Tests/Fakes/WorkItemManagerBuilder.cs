using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Core.Services.RunHosts.Local;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using Moq;

namespace ILD.Tests.Fakes;

/// <summary>
/// A <see cref="WorkItemManager"/> over a <see cref="TestDb"/> with a working default for every dependency,
/// so a test names only what it is about. A property left null gets the default.
/// </summary>
internal sealed class WorkItemManagerBuilder(TestDb db)
{
    public IRepositoryManager? RepoManager { get; set; }
    public IEventLogService? EventLog { get; set; }
    public ILoopRunStore? LoopRuns { get; set; }
    public IWorkItemServerClient? Server { get; set; }
    public IWorkItemServerOptionsResolver? ServerOptions { get; set; }
    public IIssueLinkService? IssueLinks { get; set; }
    public IWorkItemNotifier? Notifier { get; set; }
    public IWorktreePreviewService? Preview { get; set; }
    public IWorkItemScheduler? Scheduler { get; set; }
    public ILoopEngine? Engine { get; set; }
    public IRunReclaimer? RunReclaimer { get; set; }
    public IRemoteProvider? RemoteProvider { get; set; }
    public RepositoryParallelismHolds? RepositoryHolds { get; set; }
    public ConcurrencyLimitHolds? ConcurrencyHolds { get; set; }
    public IFinishedRunCleaner? FinishedRunCleaner { get; set; }
    public IRequestStore? Requests { get; set; }
    public RunPreparations? RunPreparations { get; set; }
    public AgentTerminalHolds? TerminalHolds { get; init; }
    public IWorkItemChangeFeed? ChangeFeed { get; set; }
    public IRequestEvents? RequestEvents { get; set; }
    public IWorkItemDefaultsWriter? DefaultsWriter { get; set; }
    public WorkItemPermissionCutoff? CarryOverCutoff { get; set; }
    public IRepositoryAddressBook? Addresses { get; set; }
    public IWorkItemClaims? Claims { get; set; }

    public WorkItemManager Build()
    {
        var repoManager = RepoManager ?? Mock.Of<IRepositoryManager>();
        var notifier = Notifier ?? new NoopWorkItemNotifier();
        var preview = Preview ?? new NoopPreviewService();
        var requests = Requests ?? new RequestStore(db.Context);
        var changeFeed = ChangeFeed ?? Mock.Of<IWorkItemChangeFeed>();
        var requestEvents = RequestEvents ?? new RequestEvents(requests, notifier, changeFeed);

        return new WorkItemManager(
            repoManager,
            db.Providers,
            EventLog ?? Mock.Of<IEventLogService>(),
            LoopRuns ?? db.LoopRuns,
            Server ?? db.ServerClient,
            ServerOptions ?? db.ServerOptions,
            TestActors.Instance,
            LocalRunHost.Shared,
            IssueLinks ?? NoIssueLinks.Instance,
            notifier,
            preview,
            Scheduler ?? Mock.Of<IWorkItemScheduler>(),
            Engine ?? Mock.Of<ILoopEngine>(),
            new RunDeleter(
                RunReclaimer ?? new RunReclaimer(repoManager, db.Providers, LocalRunHost.Shared, new AgentTerminalHolds(), preview, notifier),
                LoopRuns ?? db.LoopRuns, requests, requestEvents, Mock.Of<IRunChecks>()),
            RemoteProvider ?? Mock.Of<IRemoteProvider>(),
            RepositoryHolds ?? new RepositoryParallelismHolds(),
            FinishedRunCleaner ?? Mock.Of<IFinishedRunCleaner>(),
            requests,
            RunPreparations ?? new RunPreparations(),
            changeFeed,
            new AgentAttachmentStore(db.Context),
            requestEvents,
            DefaultsWriter ?? Mock.Of<IWorkItemDefaultsWriter>(),
            // Nothing was made before the epoch, so no item carries its tags over.
            CarryOverCutoff ?? TestPermissionCutoff.At(db, DateTime.UnixEpoch),
            new EveryItemHasALoop(db),
            db.LoopTemplates,
            TerminalHolds ?? new AgentTerminalHolds(),
            Addresses ?? new AddressPerRepository(db),
            ConcurrencyHolds ?? new ConcurrencyLimitHolds(),
            claims: Claims);
    }
}
