using ILD.Data.Entities;
namespace ILD.Core.Services.Interfaces;

/// <summary>
/// Well-known <see cref="ILD.Data.Entities.AppSetting"/> keys.
/// </summary>
public static class AppSettingKeys
{
    public const string SchedulerMaxConcurrent = "scheduler.maxConcurrent";
    public const string SchedulerIsPaused = "scheduler.isPaused";

    /// <summary>The name this ILD shows on every ILD of its board; unset or blank is the default (<see cref="IInstanceIdentity.Name"/>).</summary>
    public const string InstanceName = "instance.name";

    /// <summary>What runs commit under unless their repository's remote provider says otherwise, as <c>Name &lt;email&gt;</c>; unset or empty is the environment's.</summary>
    public const string CommitIdentity = "git.commitIdentity";

    /// <summary>
    /// Where the first-run "Set up ILD" checklist is: empty before it is first read, <c>started</c> once it has been shown,
    /// <c>completed</c> once a repository, an AI provider, a loop and a work item exist (at once on an install that had the
    /// first three already), <c>dismissed</c> when a person hid it. An instance flag, never cleared after the last two,
    /// so deleting the last repository later does not bring the checklist back.
    /// </summary>
    public const string SetupState = "Setup.State";
    public const string SetupStarted = "started";
    public const string SetupCompleted = "completed";
    public const string SetupDismissed = "dismissed";

    public const int DefaultMaxConcurrent = 5;
    public const bool DefaultIsPaused = false;

    /// <summary>
    /// How long a finished run's record — node path, event log, feedback, PR
    /// snapshot — is kept: the worktree retention sweeper deletes the run once
    /// its work item is Done and the run finished more than this many days ago.
    /// <c>0</c> deletes it at the next sweep. Its worktree, branch and session
    /// snapshots go when it ends, whatever this says. 14 by default, so a run
    /// lasts from one weekly retro to the next.
    /// </summary>
    public const string RunRetentionDays = "run.retentionDays";
    public const int DefaultRunRetentionDays = 14;

    // WorkItem server connection settings (previously stored per RemoteProvider).
    /// <summary>When the permissions arrived (ISO 8601, UTC), recorded once: only a work item created before it has its <c>AutoMerge</c> and <c>HIL</c> tags carried over (ADR-0047).</summary>
    public const string WorkItemPermissionsCarryOverCutoff = "workItemPermissions.carryOverCutoff";

    public const string WorkItemServerUrl = "workItemServer.url";
    public const string WorkItemServerApiKey = "workItemServer.apiKey";
    /// <summary>What the server last answered as itself; runs of another server's items are left alone.</summary>
    public const string WorkItemServerId = LoopRun.ServerIdSetting;
    /// <summary>The address that answer came from, which an older server or a proxy's 404 cannot take back.</summary>
    public const string WorkItemServerAnsweredUrl = "workItemServer.answeredUrl";
    public const string WorkItemServerPollIntervalSeconds = "workItemServer.pollIntervalSeconds";
    public const string WorkItemServerGraceIntervalSeconds = "workItemServer.graceIntervalSeconds";

    public const int DefaultPollIntervalSeconds = 60;
    public const int DefaultGraceIntervalSeconds = 5;

    /// <summary>
    /// Seconds between PR heartbeat poller passes. The poller fetches a fresh PR
    /// snapshot for every run parked at a PR node awaiting merge.
    /// </summary>
    public const string PrHeartbeatSeconds = "pr.heartbeatSeconds";
    public const int DefaultPrHeartbeatSeconds = 60;

    /// <summary>
    /// How many AI nodes a run may execute between human interactions before
    /// the engine parks it for a person. Counted per run and reset by every
    /// human touch, so a conversational graph that alternates AI and Human
    /// never approaches it — only a graph looping through AI nodes on its own
    /// does. <c>0</c> is not allowed; the run would never get to start.
    /// </summary>
    public const string MaxAiTraversals = "ai.maxTraversals";
    public const int DefaultMaxAiTraversals = 25;

    /// <summary>
    /// Whether ILD retries a run parked by a Provider Interruption
    /// (<c>HaltReason.Throttled</c>) on its own, rather than leaving it for a
    /// person to Resume. Off by default, and a run whose automatic retries run
    /// out parks for a human anyway — which is what happens for every such park
    /// while this is off.
    /// </summary>
    public const string ThrottleAutoResume = "throttle.autoResume";
    public const bool DefaultThrottleAutoResume = false;

    /// <summary>
    /// Minutes a Provider Interruption park waits before each automatic retry.
    /// A reset time stated in the provider's own notice can push an attempt
    /// later than this, never earlier.
    /// </summary>
    public const string ThrottleRetryDelayMinutes = "throttle.retryDelayMinutes";
    public const int DefaultThrottleRetryDelayMinutes = 60;

    /// <summary>
    /// Automatic retries a run may spend before it is left parked for a person,
    /// counted — like <see cref="MaxAiTraversals"/> — since a human last touched
    /// the run.
    /// </summary>
    public const string ThrottleMaxRetries = "throttle.maxRetries";
    public const int DefaultThrottleMaxRetries = 6;

    /// <summary>
    /// Days a sign-in survives without being used. Re-evaluated on every
    /// request, so lowering it signs idle devices out immediately. <c>0</c>
    /// disables idle expiry.
    /// </summary>
    public const string SessionIdleDays = "session.idleDays";
    public const int DefaultSessionIdleDays = 30;

    /// <summary>
    /// Days a sign-in survives however active it is. Fixed when the session is
    /// created, so a change applies to sign-ins made after it. <c>0</c> disables
    /// the absolute cap.
    /// </summary>
    public const string SessionMaxDays = "session.maxDays";
    public const int DefaultSessionMaxDays = 90;

    /// <summary>
    /// How the egress proxy judges an agent connection: <c>monitor</c> records every
    /// destination and allows it, <c>off</c> launches agents without the proxy at all (nothing
    /// is recorded; connections that were proxied before the switch are judged as
    /// <c>monitor</c>), <c>whitelist</c> allows only listed hosts,
    /// <c>blacklist</c> blocks only listed hosts. The lists themselves live in
    /// <c>NetworkPolicyEntries</c>, not in a setting value.
    /// </summary>
    public const string NetworkMode = "network.mode";
    public const string DefaultNetworkMode = "monitor";

    /// <summary>
    /// Days a destination stays in the network log before the retention sweeper
    /// deletes it. <c>0</c> keeps the log forever, and
    /// <see cref="MaxNetworkLogRetentionDays"/> is the ceiling both the write
    /// path and the read path hold the value to — a longer window than that
    /// cannot be turned into a cutoff date at all.
    /// </summary>
    public const string NetworkLogRetentionDays = "network.logRetentionDays";
    public const int DefaultNetworkLogRetentionDays = 30;
    public const int MaxNetworkLogRetentionDays = 3650;

    /// <summary>Whether a model titles each chat from its first exchange; off by default.</summary>
    public const string ChatSmartTitles = "chat.smartTitles";
    public const bool DefaultChatSmartTitles = false;

    /// <summary>The agent tag chat titles run on, resolved as an AI node's tag is.</summary>
    public const string ChatTitleProviderTag = "chat.titleProviderTag";
    public const string DefaultChatTitleProviderTag = "";

    /// <summary>How many of a chat's messages may each be followed by a title attempt while it is untitled.</summary>
    public const string ChatTitleMaxAttempts = "chat.titleMaxAttempts";
    public const int DefaultChatTitleMaxAttempts = 3;
    public const int MaxChatTitleMaxAttempts = 10;

    /// <summary>Whether unstarred chats with no new message for <see cref="ChatAutoDeleteInactiveDays"/> are deleted; off by default.</summary>
    public const string ChatAutoDeleteInactive = "chat.autoDeleteInactive";
    public const bool DefaultChatAutoDeleteInactive = false;

    /// <summary>
    /// Days since a chat's newest message (or, with none, its creation) after which
    /// it counts as inactive. <see cref="MaxChatAutoDeleteInactiveDays"/> is the
    /// ceiling both the write path and the read path hold the value to.
    /// </summary>
    public const string ChatAutoDeleteInactiveDays = "chat.autoDeleteInactiveDays";
    public const int DefaultChatAutoDeleteInactiveDays = 14;
    public const int MaxChatAutoDeleteInactiveDays = 3650;

    /// <summary>
    /// The most characters a global variable's value may have when it is
    /// created or edited. Lowering it leaves existing values alone; the next
    /// edit of one must fit. The ceiling is the column width.
    /// </summary>
    public const string GlobalVariableMaxLength = "globalVariables.maxLength";
    public const int DefaultGlobalVariableMaxLength = 4000;
    public const int MaxGlobalVariableMaxLength = 8192;

    // Settings → Tools. Until a person saves one, its value is the one the environment gives (ToolSettings).
    public const string ToolsAutoUpdate = "tools.autoUpdate";
    public const string ToolsWaitDays = "tools.waitDays";
    public const string AgentsAutoUpdate = "tools.agentsAutoUpdate";
    public const string AgentsWaitDays = "tools.agentsWaitDays";
    public const string LanguagesWaitDays = "tools.languagesWaitDays";
    /// <summary><c>0</c> means nothing is removed for going unused.</summary>
    public const string ToolsUnusedDays = "tools.unusedDays";
    public const int MaxToolWaitDays = 365;
    public const int MaxToolsUnusedDays = 3650;

    /// <summary>The operator's texts about single tasks, each added where an agent does its task; empty by default.</summary>
    public const string AgentInstructionsCreateWorkItem = "agentInstructions.createWorkItem";
    public const string AgentInstructionsUpdateWorkItem = "agentInstructions.updateWorkItem";
    public const string AgentInstructionsComment = "agentInstructions.comment";
    public const string AgentInstructionsChatTitle = "agentInstructions.chatTitle";
    /// <summary>Small enough that a tool description with its text stays under the length an agent CLI cuts it at.</summary>
    public const int MaxAgentInstructionsLength = 500;
}

/// <summary>
/// Reads scheduler runtime settings from the AppSettings table, with safe defaults.
/// </summary>
public interface ISchedulerSettingsService
{
    Task<int> GetMaxConcurrentAsync(CancellationToken ct = default);
    Task<bool> GetIsPausedAsync(CancellationToken ct = default);

    /// <summary>
    /// Run retention window in days: a run is deleted once its work item is Done and it finished more than this many days ago; <c>0</c> means the next sweep.
    /// </summary>
    Task<int> GetRunRetentionDaysAsync(CancellationToken ct = default);

    /// <summary>Seconds between PR heartbeat poller passes (minimum 1).</summary>
    Task<int> GetPrHeartbeatSecondsAsync(CancellationToken ct = default);

    /// <summary>AI nodes a run may execute between human interactions (minimum 1).</summary>
    Task<int> GetMaxAiTraversalsAsync(CancellationToken ct = default);

    /// <summary>Whether ILD retries a Provider Interruption park itself instead of a person.</summary>
    Task<bool> GetThrottleAutoResumeAsync(CancellationToken ct = default);

    /// <summary>Minutes between automatic retries of a Provider Interruption park (minimum 1).</summary>
    Task<int> GetThrottleRetryDelayMinutesAsync(CancellationToken ct = default);

    /// <summary>Automatic retries a run may spend before it parks for a person (minimum 1).</summary>
    Task<int> GetThrottleMaxRetriesAsync(CancellationToken ct = default);

    /// <summary>
    /// Network log retention window in days, never above
    /// <see cref="AppSettingKeys.MaxNetworkLogRetentionDays"/>; <c>0</c> means
    /// never sweep.
    /// </summary>
    Task<int> GetNetworkLogRetentionDaysAsync(CancellationToken ct = default);

    /// <summary>Whether inactive, unstarred chats are deleted automatically.</summary>
    Task<bool> GetChatAutoDeleteInactiveAsync(CancellationToken ct = default);

    /// <summary>
    /// Days without a new message after which a chat counts as inactive, between 1
    /// and <see cref="AppSettingKeys.MaxChatAutoDeleteInactiveDays"/>.
    /// </summary>
    Task<int> GetChatAutoDeleteInactiveDaysAsync(CancellationToken ct = default);

    /// <summary>
    /// The most characters a global variable's value may have, between 1 and
    /// <see cref="AppSettingKeys.MaxGlobalVariableMaxLength"/>.
    /// </summary>
    Task<int> GetGlobalVariableMaxLengthAsync(CancellationToken ct = default);
}
