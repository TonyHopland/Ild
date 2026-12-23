using ILD.Data.Enums;

namespace ILD.Data.DTOs;

public record AgentExecutionContext(
    Entities.AiProvider Provider,
    string Prompt,
    LoopRunContext RunContext,
    int ExecutionCount,
    CancellationToken Cancel,
    Func<string, Task>? ProgressCallback = null,
    IReadOnlyList<string>? ToolAllowlist = null,
    string? SessionId = null,
    string? IncomingSessionId = null,
    bool ManageSession = false,
    // Invoked by the adapter with the agent's session id the first time it is
    // seen mid-stream, so the run can be halted and later resumed against the
    // SAME session. Fires at most once per execution; best-effort (never throws).
    Action<string>? OnSessionId = null,
    // When set (managed sessions only), the adapter first materializes a copy of
    // this source session's transcript under <see cref="SessionId"/> — the fresh
    // destination id — leaving the source untouched, then continues on the copy.
    // This is the fork primitive; <see cref="SessionId"/> is the fork's id.
    string? ForkFromSessionId = null,
    // Set when this execution belongs to a standalone Chat Session rather than a
    // LoopRun (see ADR-0010). When present, managed-session snapshots are keyed on
    // the chat session, and the ILD MCP server is told the chat session id (so
    // created work items are stamped with it) instead of a loop-run id.
    Guid? ChatSessionId = null,
    // Extra absolute directories the agent may read/write outside its working
    // directory, granted per-turn (ADR-0011). The Chat Context uses this to expose
    // the open work item's active-run worktree without relocating the agent's cwd:
    // claude maps each to an extra `--add-dir`, opencode/pi to their allowed-dir
    // config. Null/empty means scratch (cwd) only.
    IReadOnlyList<string>? AdditionalAllowedDirectories = null,
    // Set over everything else in the environment of every process the adapter
    // starts for this execution: the run's package feed credentials. Null when
    // there is nothing to add.
    IReadOnlyDictionary<string, string>? Environment = null,
    // No tools at all and no MCP servers, whatever ToolAllowlist says; check
    // the provider type's AgentAdapterTraits.SupportsNoTools first.
    bool NoTools = false,
    // The network mode in force when this execution was launched; every process the
    // adapter starts for it follows it (ADR-0019). A site that forgets it launches
    // proxied, as before the Off mode existed.
    NetworkMode NetworkMode = NetworkMode.Monitor,
    // Files in the agent read root that ILD wrote for the whole execution (the package feed npm config) and that
    // arguments or environment of its launches point at; a launch's own files are declared by its adapter.
    IReadOnlyList<string>? AgentFiles = null,
    // The token the launch's MCP server calls the agent API with; it names this run or chat, and ILD revokes it when the launch ends.
    string? AgentApiToken = null,
    // Called with the whole set of background work the CLI is waiting for each time it changes, when the CLI reports it (empty when
    // it ends). For the run's live view only; never part of the result.
    Func<IReadOnlyList<RunBackgroundTask>, Task>? OnBackgroundTasks = null,
    // The files among AgentFiles that are programs (the check shim's wrappers), which a host that copies them into the run makes executable.
    IReadOnlyList<string>? AgentExecutables = null,
    // The tool groups a chat turn lists, as comma-separated names, none when null or empty (ADR-0050): the actor permissions and scope that are
    // not off. Only what is listed; every call is checked against the chat's permissions when it is made.
    string? ToolGroups = null,
    // The loop variables the node's prompt template uses, with their sizes, so a prompt too large to start the agent with can name
    // the largest of them. Null where the prompt is not a template.
    IReadOnlyList<PromptVariableSize>? PromptVariables = null,
    // Called when the CLI says it is waiting to retry a temporary provider fault: which attempt is next and how many it makes (Claude Code's
    // `api_retry`). For the chat's live view only; never part of the result.
    Func<int, int, Task>? OnProviderRetry = null,
    // The CLI is opened in a terminal for a person, with its own UI: no prompt is sent and no output is parsed. SessionId is the
    // session it runs on, and IncomingSessionId is set when that one is continued rather than started.
    bool Interactive = false
);
