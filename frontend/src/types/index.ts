export interface User {
  id: string;
  username: string;
  createdAt: string;
  /** The password is still the one the server's environment holds. */
  usesEnvironmentPassword?: boolean;
}

export interface AuthState {
  user: User | null;
  token: string | null;
  isAuthenticated: boolean;
  isLoading: boolean;
  /** Set once the server failed to say who is signed in, while it is asked again. */
  notAnswering?: boolean;
  login: (username: string, password: string) => Promise<void>;
  logout: () => Promise<void>;
  /** Asks the server again who is signed in. */
  refreshUser?: () => Promise<void>;
}

export enum WorkItemStatus {
  Backlog = "Backlog",
  WorkQueue = "WorkQueue",
  Ready = "Ready",
  Running = "Running",
  HumanFeedback = "HumanFeedback",
  WaitingForIld = "WaitingForIld",
  Done = "Done",
}

/**
 * How a work item overrides the AI agent its AI nodes run against.
 * {@link None} leaves each node's own agent choice untouched;
 * {@link OverrideDefault} swaps only nodes that fell back to the default
 * agent; {@link OverrideAll} swaps every AI node regardless of what the
 * loop pinned. Mirrors the backend's AiProviderOverrideMode.
 */
export enum AiProviderOverrideMode {
  None = "None",
  OverrideDefault = "OverrideDefault",
  OverrideAll = "OverrideAll",
}

export type WorkItemPermissionState = "ask" | "allow";

/** The five work item permissions (ADR-0047). */
export interface WorkItemPermissions {
  openPr: WorkItemPermissionState;
  merge: WorkItemPermissionState;
  prComments: WorkItemPermissionState;
  issueComments: WorkItemPermissionState;
  createWorkItems: WorkItemPermissionState;
}

/** What moving a card to a column does, as the server decides it. */
export interface WorkItemMove {
  column: WorkItemStatus;
  allowed: boolean;
  /** Why it is not allowed, or what the confirmation is about. */
  reason?: string | null;
  confirm?: "endsRun" | "pastRepositoryLimit" | null;
  /** The run the move abandons, with `endsRun`. */
  runId?: string | null;
}

export interface WorkItem {
  /** One entry for every column but the item's own; absent while what was read is out of date. */
  moves?: WorkItemMove[];
  id: string;
  title: string;
  description: string;
  status: WorkItemStatus;
  /** The item's place in the board order: lower comes first, see `compareServerOrder`. */
  priority: number;
  tags: string[];
  /** Deprecated: {@link loopName} is the loop the item runs. The server may still return it. */
  loopTemplateId?: string;
  loopTemplateVersion?: string;
  /** This ILD's repository with the item's address; null when none has it, or several do and the item names none of them. */
  repositoryId: string | null;
  /** The repository an item from before addresses names by id, until a person confirms it; only filters go by it. */
  unconfirmedRepositoryId?: string | null;
  /** The repository the item names, such as `github.com/owner/repo`; null when it names none. */
  repositoryAddress?: string | null;
  /** The loop that runs the item, whether or not this ILD has it; null until it is chosen. */
  loopName?: string | null;
  /** Why this ILD cannot start the item, whatever its repository's limit or the scheduler says; null when it can. */
  startBlock?: StartBlock | null;
  /**
   * Repository the current run was created on, which an edit to
   * {@link repositoryId} never moves. The item's own repository when there is
   * no current run. Anything acting on the run's worktree or preview uses this.
   */
  runRepositoryId?: string | null;
  /**
   * AI agent override for this item's AI nodes. Defaults to
   * {@link AiProviderOverrideMode.None}. {@link aiProviderOverrideId} names the
   * agent the override targets.
   */
  aiProviderOverride?: AiProviderOverrideMode;
  aiProviderOverrideId?: string | null;
  /** The agent the override targets, by name. With it, a null {@link aiProviderOverrideId} says this ILD has none, or several, of that name. */
  agentName?: string | null;
  /** The override targets an agent this ILD does not have or cannot tell, whether or not {@link agentName} names it. */
  agentIsMissing?: boolean;
  /**
   * Custom branch name used verbatim by every run of this item, with no
   * `-run-<n>` suffix. Blank/null keeps the generated per-run name. Unlike
   * {@link branchName} — the branch the current run actually landed on — this is
   * the item's own setting and only takes effect on its next run.
   */
  branchNameOverride?: string | null;
  /**
   * Branch every run of this item starts from — what its worktree is reset to
   * and rebased onto, and what its PR targets. Blank/null uses the repository's
   * default branch. Only takes effect on the item's next run, and the branch
   * must exist on the remote when that run starts.
   */
  baseBranchOverride?: string | null;
  prUrl: string | null;
  pullRequestBranch: string | null;
  humanFeedbackReason: string | null;
  /**
   * Why the item waits on a person when no run says so, such as a start that
   * failed before its run existed. Null once a run starts.
   */
  statusReason?: string | null;
  statusReasonAt?: string | null;
  /** Which ILD on this board works on the item; absent from a server without claims. */
  claim?: WorkItemClaim | null;
  humanFeedbackActions: string | null;
  createdAt: string;
  /** When the WorkItem server last changed the item; moves with every change its history records. */
  updatedAt?: string | null;
  startedAt: string | null;
  completedAt: string | null;
  currentLoopRunId: string | null;
  /** The item's newest run in any status, a completed one included; null when it has none. */
  latestLoopRunId?: string | null;
  /** Label of the node the active run is currently executing; null when idle. */
  currentNodeLabel?: string | null;
  /** True while the run host is making the run's container or pod, before its first command can run. */
  preparingContainer?: boolean;
  worktreePath?: string | null;
  branchName?: string | null;
  /**
   * Forge web page of {@link branchName}, set only by the single work item read
   * and only once the branch has been pushed. Null or absent otherwise.
   */
  branchUrl?: string | null;
  /** Why the run's worktree cannot be read, when its pod is gone. Null or absent otherwise. */
  worktreeProblem?: string | null;
  dependencyIds: string[];
  isPreviewRunning?: boolean;
  /** Overall preview state: running, partial, failed, starting or stopped. */
  previewState?: string;
  /**
   * Badge-relevant PR status from the current run's heartbeat snapshot, surfaced
   * so the taskboard card can show the PR's CI/review/merge tags while the item
   * is parked awaiting human feedback. Null/undefined when there is no snapshot.
   */
  prStatus?: WorkItemPrStatus | null;
  /**
   * Every PR ever opened against this item, newest first and deduplicated by
   * URL. Unlike {@link prUrl} — which only shows the *current* run's PR and so
   * empties out once the run finishes — these belong to the work item itself
   * and are held by the WorkItem server, so they outlive the run, the move to
   * Done, the retention sweep of the run row, and the ILD instance (WI-203).
   */
  pullRequests?: WorkItemPullRequest[] | null;
  /**
   * The files attached to this item, held by the WorkItem server. The metadata
   * rides on the item itself, so a view that lists them needs no second fetch;
   * the bytes are only ever fetched one attachment at a time.
   */
  attachments?: WorkItemAttachment[] | null;
  /** Ids among the attachments that a run agent uploaded, so the list can tell them from a person's. */
  agentUploadedAttachmentIds?: string[] | null;
  /** Requests of every kind on this item still waiting for a person. */
  pendingRequestCount?: number;
  /** The issue this work item is linked to, on any server. */
  issueUrl?: string | null;
  /** The item's permissions, or its repository's defaults until they are written. */
  permissions?: WorkItemPermissions;
  /**
   * Set on a Ready item the latest scheduler pass held back because its
   * repository had reached its parallelism limit; null otherwise.
   */
  repositoryParallelismHold?: RepositoryParallelismHold | null;
  /** Set on a Ready item the latest scheduler pass left waiting for a free slot; null otherwise. */
  concurrencyLimitHold?: ConcurrencyLimitHold | null;
  /** Set on a Ready item that waits because another claimed item uses its custom branch. */
  branchHold?: { reason: string } | null;
}

/** An ILD that holds a work item, by the name and address it gave itself. */
export interface ClaimHolder {
  name: string;
  url: string | null;
  /** Null when the server does not know it. */
  lastSeenAt: string | null;
  /** When the item becomes free unless the holder is heard from; null when that is not known. */
  expiresAt: string | null;
}

/** The end of a claim whose holder stopped answering; kept until the item is claimed or moved. */
export interface ClaimLapse {
  name: string;
  wasMine: boolean;
  at: string;
}

export interface WorkItemClaim {
  holder: ClaimHolder | null;
  /** Whether the holder is this ILD. */
  isMine: boolean;
  lapsed: ClaimLapse | null;
}

/** How this ILD is known to the others on its board. */
export interface InstanceInfo {
  name: string;
  /** The name comes from ILD_INSTANCE_NAME, so it cannot be changed here. */
  nameFromEnvironment: boolean;
  url: string | null;
  /** The other ILDs that use the same name. */
  sameName: { name: string; lastSeenAt: string }[];
  /** Whether the WorkItem Server knows another ILD at all. */
  hasOthers: boolean;
}

export interface StartBlock {
  /** Why, as every screen and agent says it. */
  reason: string;
  kind:
    | "missingRepository"
    | "noRepositoryAddress"
    | "severalRepositoriesMatch"
    | "noRepositorySet"
    | "missingLoop"
    | "noLoopSet"
    | "severalLoopsMatch"
    | "missingAgent"
    | "severalAgentsMatch";
  /** The address, loop or AI agent it is about. */
  name?: string | null;
}

/** A repository's slot count and limit as of the scheduler pass that held an item back. */
export interface RepositoryParallelismHold {
  inProgress: number;
  limit: number;
}

/** How the instance's slots were used as of the scheduler pass that held an item back. */
export interface ConcurrencyLimitHold {
  inUse: number;
  limit: number;
  waitingForPerson: number;
}

export type WorkItemHistoryKind = "Created" | "Baseline" | "Changed" | "Deleted";

export type WorkItemActorKind = "Human" | "Agent" | "Chat" | "System" | "ExternalAgent";

/**
 * One field of one save in a work item's history, newest first, with the value it
 * replaced already paired by the server. The rows of one save share
 * {@link saveId}. Only the time, user, field and values are always there: the
 * actor's kind, detail and work item are attribution a tracker may not have.
 */
export interface WorkItemHistoryEntry {
  saveId: string;
  timestamp: string;
  /** Baseline: the item's values when history began, not its original ones. */
  kind: WorkItemHistoryKind;
  /** Null only on a Baseline whose item never recorded its creator. */
  username: string | null;
  actorKind?: WorkItemActorKind | null;
  /** What acted for the user: a loop run's step, a chat, an edit proposal, a system process. */
  actorDetail?: string | null;
  /** The work item the acting loop run was working on. */
  actorWorkItemId?: string | null;
  field: string;
  /** Null for a field's first entry, and always for an event (pullRequest.linked, pullRequest.merged, deleted). */
  oldValue: string | null;
  newValue: string | null;
  reason?: string | null;
}

/** What a work item edit request proposes, against the item as it was when proposed. */
export interface WorkItemEditChanges {
  /** Null or absent means the field is not part of the proposal; a blank override clears it. */
  proposed: {
    title?: string | null;
    description?: string | null;
    tags?: string[] | null;
    branchNameOverride?: string | null;
    baseBranchOverride?: string | null;
    addDependencies?: EditProposalDependency[] | null;
    removeDependencies?: EditProposalDependency[] | null;
    /** The linked issue URL the proposal sets; empty proposes unlinking it. */
    linkedIssueUrl?: string | null;
  };
  /** The item's values when it was proposed, and its dependency set only when the proposal changes it. */
  snapshot: {
    title: string | null;
    description: string | null;
    tags: string[] | null;
    branchNameOverride: string | null;
    baseBranchOverride: string | null;
    dependencies?: string[] | null;
    /** The work item's link when the proposal was made. */
    linkedIssueUrl?: string | null;
  };
  rationale: string | null;
}

/** A work item an edit proposal names as a dependency; title is null once that item no longer exists. */
export interface EditProposalDependency {
  id: string;
  title: string | null;
}

/** One file attached to a {@link WorkItem} — its metadata, never its bytes. */
export interface WorkItemAttachment {
  id: string;
  fileName: string;
  contentType: string;
  sizeBytes: number;
  createdAt?: string | null;
}

/**
 * What an upload has to stay within, as configured on this instance. Read-only,
 * and the server enforces them regardless — a client reads them so it can refuse
 * a file the human picked before spending the upload on it.
 */
export interface AttachmentLimits {
  maxBytesPerFile: number;
  maxFilesPerRequest: number;
  maxTotalBytesPerWorkItem: number;
}

/**
 * Where loop runs execute, as the environment of this instance chose. `warning` is present only when the
 * host can say that its setup should be fixed, such as a container socket that is root on the machine.
 */
export interface RunHostInfo {
  kind: "local" | "container" | "kubernetes";
  warning?: string | null;
}

/**
 * One PR in a {@link WorkItem}'s history (mirrors the backend's
 * WorkItemPullRequest). Self-contained, because the runs it came from may
 * already have been reclaimed.
 */
export interface WorkItemPullRequest {
  url: string;
  /**
   * The most recent run that reported this PR and still exists — the run that
   * opened it, unless a later run pointed back at the same PR. Null when no
   * such run is left to link to.
   */
  runId: string | null;
  merged: boolean;
  /**
   * Last known badge state. Read from the run's PR snapshot, which is
   * ILD-local and throwaway — null once that run is gone.
   */
  status?: WorkItemPrStatus | null;
  createdAt?: string | null;
}

/**
 * Compact PR status carried on a {@link WorkItem} (mirrors the backend's
 * WorkItemPrStatus): the badge-relevant subset of {@link RemotePrSnapshot}, and
 * the merge gate's verdict on it.
 */
export interface WorkItemPrStatus {
  state: string;
  merged: boolean;
  mergeable: boolean | null;
  mergeableState: string | null;
  ci: RemotePrCiStatus;
  approved: boolean;
  changesRequested: boolean;
  /** Why ILD would refuse to merge it; null when nothing it knows of stands in the way. */
  mergeRefusal?: string | null;
}

export interface WorktreePreviewProfile {
  name: string;
  /** The profile never gets the repository's preview `.env` or kept preview data. */
  selfContained?: boolean;
  services: WorktreePreviewService[];
}

export interface WorktreePreviewService {
  name: string;
  portAlias: string;
  status: string;
  port: number | null;
  suggestedPort: number | null;
  /** Marked "public": true in ild.config.json: what "Open App" opens. */
  public?: boolean;
  healthUrl: string | null;
  publicUrl: string | null;
  /** The name the service asked for in ild.config.json. */
  hostname?: string | null;
  /** The fixed address it answers at while it has that name. */
  hostnameUrl?: string | null;
  /** The work item that had the name when this service started. */
  hostnameTakenBy?: string | null;
  /** http://127.0.0.1:<port>, the address that works from inside the run. */
  localUrl: string | null;
  /** The address the calling agent can open; set only on the agent API. */
  agentUrl: string | null;
  logFilePath: string | null;
  processId: number | null;
  exitCode: number | null;
  /** Why the service failed to start, when its status is failed. */
  error?: string | null;
  /** Names of the other services whose port aliases this one references. */
  dependsOn?: string[];
}

/** Tail of a preview service's captured stdout/stderr log. */
export interface WorktreePreviewLog {
  service: string;
  content: string | null;
}

/** One service's entry in ild.config.json, as raw JSON for in-place editing. */
export interface WorktreePreviewServiceConfig {
  service: string;
  config: string | null;
}

export interface WorktreePreview {
  configured: boolean;
  state: string;
  worktreePath: string;
  configPath: string | null;
  profileName: string | null;
  /** Every profile in the config with its services as stopped rows, for choosing which one to start. */
  profiles?: WorktreePreviewProfile[];
  publicHost: string | null;
  stateDirectory: string | null;

  message: string | null;
  /** The install step a start is on; null unless the state is installing. */
  install?: { index: number; total: number; command: string } | null;
  services: WorktreePreviewService[];
}

/** A file's change status relative to the default branch's fork point. */
export type WorktreeFileChangeStatus = "none" | "added" | "modified" | "deleted";

export interface WorktreeFileEntry {
  path: string;
  changeStatus: WorktreeFileChangeStatus;
}

export interface WorktreeFiles {
  worktreePath: string;
  files: WorktreeFileEntry[];
}

/** One of the run branch's own commits. Every SHA is a full one. */
export interface WorktreeCommit {
  sha: string;
  /** The first parent: the commit this one follows on the branch. */
  parentSha: string;
  subject: string;
}

/**
 * The run branch's first-parent commits after its fork point, newest first.
 * `baseSha` is that fork point; it is null, with no commits, when the server
 * could not resolve one — no diff range can be asked for then.
 */
export interface WorktreeCommits {
  baseSha: string | null;
  commits: WorktreeCommit[];
}

/**
 * The span of history the Files tab diffs. `from` (exclusive) defaults to the
 * fork point; without `to` the span ends at the working tree, uncommitted and
 * untracked files included, and with it at that commit. Only SHAs from
 * {@link WorktreeCommits} are accepted.
 */
export interface WorktreeDiffRange {
  from?: string;
  to?: string;
}

/**
 * What a pull of the run branch did, or why it could not. `DirtyWorktree` and
 * `Conflict` come back on a 200 with `success: false` — they are answers the
 * caller has to act on, not transport errors.
 */
export type PullBranchOutcome =
  | "Updated"
  | "AlreadyUpToDate"
  | "NoRemoteBranch"
  | "DirtyWorktree"
  | "Conflict"
  | "RebaseRefused";

export interface PullBranchResult {
  outcome: PullBranchOutcome;
  success: boolean;
  branch: string | null;
  message: string;
  /** Conflicted paths for `Conflict`, uncommitted ones for `DirtyWorktree`. */
  files: string[];
}

/** The taskboard filter the server applies to a column's page and to the per-status counts. */
export interface WorkItemListFilter {
  search?: string;
  repositoryId?: string;
  /** An item must carry every one of these tags. */
  tags?: string[];
}

/** One column's window of the board listing: the items in any of its statuses, in one board order. */
export interface WorkItemPageQuery extends WorkItemListFilter {
  statuses: WorkItemStatus[];
  skip: number;
  take: number;
}

/** A page of work items, in board order, and how many match its filter across every page. */
export interface WorkItemPage {
  items: WorkItem[];
  total: number;
}

/**
 * What the server makes of a custom branch name. `error` means it cannot be
 * saved at all; `warning` means it is legal but held by something, which is advice
 * rather than a refusal — the binding check happens when the run starts.
 */
export interface BranchNameCheck {
  error: string | null;
  warning: string | null;
  /** Whether the branch is on the remote; `unknown` when the remote was not heard from. */
  state: "existing" | "new" | "unknown" | null;
  /** The base a new branch is created from, or null when no repository is known. */
  baseBranch: string | null;
}

export interface WorktreeFileContent {
  path: string;
  changeStatus: WorktreeFileChangeStatus;
  content: string | null;
  diff: string | null;
  isBinary: boolean;
  /**
   * Set together with {@link imageBase64} when the file is a binary image small
   * enough for the server to inline — the media type its bytes render under
   * (e.g. `image/png`). Null for every other file, including an oversized image
   * and an SVG (which is text and arrives as `content`).
   */
  imageMimeType: string | null;
  /** The image's raw bytes, base64-encoded; see {@link imageMimeType}. */
  imageBase64: string | null;
}

/**
 * An edited file on its way back to the worktree: `content` replaces the file
 * at `path` whole, and the save answers with a fresh {@link WorktreeFileContent}
 * so the viewer redraws from the file as saved — status and diff included —
 * rather than from what it had before. Only files the server handed over as
 * text can be sent back; a binary, an image and a file deleted on the branch
 * all arrive with a null `content` and are not editable.
 */
export interface WorktreeFileSaveRequest {
  path: string;
  content: string;
}

export enum NodeType {
  Start = "Start",
  Cmd = "Cmd",
  AI = "AI",
  Human = "Human",
  Prompt = "Prompt",
  SetVariable = "SetVariable",
  Check = "Check",
  PR = "PR",
  Condition = "Condition",
  Cleanup = "Cleanup",
}

export enum EdgeType {
  OnSuccess = "OnSuccess",
  OnFailure = "OnFailure",
  // Connects one of the source node's named outputs, by name. The pair
  // (edgeType, name) identifies the edge. Replaces the former OnRespond.
  Custom = "Custom",
}

/**
 * One entry of a node's `config.outputs`: every output a node has is declared
 * once, by name. `reserved` marks a PR output the server always keeps.
 * `visible` says whether the output is offered to the person answering in the
 * run; when it is not a boolean the default applies (reserved outputs hidden,
 * all others visible). `confirm: true` makes the run ask the person answering
 * to confirm before taking the output; it is left out when off. Other fields
 * are carried through untouched.
 */
export interface NodeOutput {
  name: string;
  reserved?: boolean;
  visible?: boolean;
  confirm?: boolean;
  /** Whether Enter in the run's feedback box takes this output; left out when it does not. */
  default?: boolean;
  /** The "#rrggbb" colour of the output's button in the run; left out for the default. */
  color?: string;
  [key: string]: unknown;
}

export interface LoopNode {
  id: string;
  type: NodeType;
  label: string;
  config: Record<string, unknown>;
}

export interface LoopNodeEdge {
  id: string;
  sourceNodeId: string;
  targetNodeId: string;
  edgeType: EdgeType;
  // Custom-edge key; null for default (OnSuccess) and fallback (OnFailure) edges.
  name?: string | null;
}

export enum RecoveryPolicy {
  AutoResume = "AutoResume",
  NeedsReview = "NeedsReview",
  Cancel = "Cancel",
}

export interface LoopTemplate {
  id: string;
  name: string;
  description: string;
  version: number;
  recoveryPolicy: RecoveryPolicy;
  nodes: LoopNode[];
  edges: LoopNodeEdge[];
  createdAt: string;
  updatedAt: string;
  isArchived: boolean;
}

// Export file format (ild-loop-template/v2)
export type LoopTemplateExportNode = LoopNode;

export type LoopTemplateExportEdge = LoopNodeEdge;

export interface ExportedGlobalVariable {
  name: string;
  value: string;
}

export interface LoopTemplateExport {
  $schema: "ild-loop-template/v2";
  name: string;
  description: string;
  recoveryPolicy: RecoveryPolicy;
  nodes: LoopTemplateExportNode[];
  edges: LoopTemplateExportEdge[];
  /** Present only when the exporter chose to ship the globals the loop uses. */
  globalVariables?: ExportedGlobalVariable[];
}

export enum LoopRunStatus {
  Running = "Running",
  Completed = "Completed",
  Failed = "Failed",
  Cancelled = "Cancelled",
  WaitingHuman = "WaitingHuman",
}

/**
 * Who parked a halted run. Null/absent means a human pressed Halt — which is
 * also what every row written before the field existed says.
 */
export enum HaltReason {
  Human = "Human",
  Shutdown = "Shutdown",
  /** An AI provider interrupted the node: usage/session limit, 429, overload. */
  Throttled = "Throttled",
  /** The run executed the configured maximum AI steps with no human input. */
  MaxAiTraversals = "MaxAiTraversals",
  /** The next node uses a global variable that does not exist or is empty. */
  GlobalVariableMissing = "GlobalVariableMissing",
}

export enum LoopRunNodeStatus {
  Pending = "Pending",
  Running = "Running",
  Succeeded = "Succeeded",
  Failed = "Failed",
  Skipped = "Skipped",
  WaitingHuman = "WaitingHuman",
  Interrupted = "Interrupted",
  /** No longer set: an attempt recorded while ILD waited for an agent's leftover processes, which old runs keep showing. */
  WaitingIld = "WaitingIld",
}

export interface LoopRunNode {
  id: string;
  nodeId: string;
  nodeLabel: string;
  status: LoopRunNodeStatus;
  effectiveInput: string | null;
  output: string | null;
  error: string | null;
  startedAt: string | null;
  completedAt: string | null;
  executionCount: number;
  /** Edge the engine traversed to reach this node; null for the run's first node. */
  incomingEdgeId?: string | null;
  /** Template node type (e.g. "AI"); only populated by the run-detail endpoint. */
  nodeType?: string | null;
  /** AI token/cost; null for non-AI nodes or turns with no reported usage. */
  inputTokens?: number | null;
  outputTokens?: number | null;
  costUsd?: number | null;
  /** Cache parts of inputTokens, turns the visit took (above 1 when woken again) and model id(s), when reported. */
  cacheReadTokens?: number | null;
  cacheWriteTokens?: number | null;
  turns?: number | null;
  model?: string | null;
  /** Whether Resume (continue this attempt's agent session) works; run-detail endpoint, failed or interrupted AI attempts. */
  canResume?: boolean;
  /** Why Resume is unavailable, when it is. */
  resumeUnavailableReason?: string | null;
}

export interface LoopRunAvailableSession {
  adapterName: string;
  sessionId: string;
  createdAt: string;
  updatedAt: string | null;
  isCurrent: boolean;
  /** What the loop calls the session, else the step that used it last; null for one only a terminal used. */
  name: string | null;
  // Snapshot metadata. Legacy (remove with migration B): all null for a snapshot not yet
  // converted to the current format.
  format: string | null;
  byteLength: number | null;
  eventCount: number | null;
}

/**
 * One page of a saved session snapshot: raw event lines starting at fromOffset, or for a
 * session that is one document (opencode-json), its start as a single event.
 */
export interface LoopRunSessionPreview {
  adapterName: string;
  sessionId: string;
  createdAt: string;
  updatedAt: string | null;
  format: string | null;
  byteLength: number | null;
  eventCount: number | null;
  events: string[];
  fromOffset: number;
  /** Where the page before this one ends; null when this page starts the session. */
  previousOffset: number | null;
  /** Whether the page's one event was longer than a page may be and is cut off. */
  truncated: boolean;
  // Legacy (remove with migration B): the session still waits for the background conversion;
  // the page is empty and its metadata null.
  converting: boolean;
}

export interface LoopRunVariable {
  name: string;
  value: string;
  createdAt: string;
  updatedAt: string | null;
}

/**
 * What one node execution did to one loop variable: the value it left, whether
 * it created or changed it, and whether a later write in the same run — by any
 * execution or none — overwrote that value.
 */
export interface TurnVariableChange {
  runId: string;
  runNodeId: string;
  name: string;
  value: string;
  change: "created" | "changed";
  changedLater: boolean;
  /** Only added to a variable that already held a value, so `value` is the text added. */
  appended?: boolean;
}

/**
 * What a run's container uses, as the container engine reports it. Every figure is absent when the engine does not
 * expose it, and a limit is null when the container has none.
 */
export interface ContainerStats {
  /** `unsupported` where the host gives no figures; `unavailable` when the read failed. */
  state: "running" | "stopped" | "unsupported" | "unavailable";
  cpuCores?: number | null;
  cpuLimitCores?: number | null;
  memoryBytes?: number | null;
  memoryLimitBytes?: number | null;
  networkRxBytes?: number | null;
  networkTxBytes?: number | null;
  diskReadBytes?: number | null;
  diskWriteBytes?: number | null;
}

/** What Open agent used on a run with one agent: a part of the run's totals. */
export interface AgentTerminalUsageTotals {
  agent: string;
  inputTokens: number;
  outputTokens: number;
  costUsd: number | null;
}

export interface LoopRun {
  id: string;
  workItemId: string;
  loopTemplateId: string;
  templateVersion: number;
  status: LoopRunStatus;
  currentNodeId: string | null;
  isPaused: boolean;
  isHalted?: boolean;
  /** The execution of the Human, PR or Check node the run waits on a person at; null when it is not waiting for one. */
  waitingRunNodeId?: string | null;
  /** Who parked the run, when `isHalted`; absent/null for a human's Halt. */
  haltReason?: HaltReason | string | null;
  /** Why the run waits for a person, as the engine wrote it ("Out of Memory", "Node Failed", …). */
  humanFeedbackReason?: string | null;
  /** For a GlobalVariableMissing park, the ones still missing or empty now. */
  missingGlobalVariables?: string[];
  retain?: boolean;
  worktreePath?: string | null;
  /** Whether the run's container is one VS Code can attach to; run detail only. */
  canOpenInEditor?: boolean;
  branchName?: string | null;
  /** A rename of {@link branchName} asked for and not yet applied: the engine applies it before the next node, or drops it if the branch got pushed. */
  pendingBranchName?: string | null;
  /** How the last rename request ended: "Branch renamed `a` → `b`", or "Dropped: …" with the reason. */
  branchRenameNote?: string | null;
  /** Whether {@link branchRenameNote} tells of a dropped request rather than an applied one. */
  branchRenameDropped?: boolean;
  /** Whether the run still owns a worktree or local branch to reclaim. */
  hasLocalGitState?: boolean;
  /** Whether the run lost its work item, and so keeps its worktree and branch after its end until {@link historyKeptUntil}. */
  workKept?: boolean;
  /** Why a live run is not going on, while it waits for the WorkItem Server. */
  serverWait?: string | null;
  nodeExecutionCount: number;
  /** AI nodes run since a human last touched the run; reset by every human interaction. */
  aiTraversalCount?: number;
  startedAt: string;
  completedAt: string | null;
  /**
   * Until when an ended run's history is kept: when it ended plus the retention
   * days. Null while the run has not ended, or is pinned; absent on run lists.
   */
  historyKeptUntil?: string | null;
  /** Run-level token/cost totals summed from the run's nodes. */
  totalInputTokens?: number;
  totalOutputTokens?: number;
  totalCostUsd?: number | null;
  /** Run detail only. */
  agentTerminalUsage?: AgentTerminalUsageTotals[];
  availableSessions?: LoopRunAvailableSession[];
  availableVariables?: LoopRunVariable[];
  nodes: LoopRunNode[];
  /** The run's linked PR URL, if a PR node has opened one. */
  prUrl?: string | null;
  /** Full PR snapshot from the heartbeat poller; null until the first poll. */
  prSnapshot?: RemotePrSnapshot | null;
  /** What this round intends to write on the PR but has not written yet. */
  prQueuedWrites?: PrQueuedWrite[] | null;
  /**
   * Where ILD's merge of the PR stands when the work item's Merge permission is Allow: null
   * until it claims its one attempt on a head (`IldMerging`), then `IldMerged` or `IldFailed`.
   * `Native`, `IldPendingUnconfirmed` and `Disarming` come from an earlier version that
   * turned on the provider's own auto-merge, which ILD is cancelling; `Disarmed` once it has.
   * `IldPending` is an earlier version's name for null.
   */
  prAutoMerge?:
    | "Native"
    | "IldPending"
    | "IldPendingUnconfirmed"
    | "IldMerging"
    | "IldMerged"
    | "IldFailed"
    | "Disarmed"
    | "Disarming"
    | null;
  /** Why ILD could not merge the PR while `prAutoMerge` is `IldFailed`, or that it could not cancel the provider's auto-merge an earlier version turned on. */
  prAutoMergeError?: string | null;
  /** Why the last read of the PR may not be merged (no CI, CI not green, a block at the provider); null when it may. */
  prMergeRefusal?: string | null;
  /** ILD's failed merge was on an earlier head: the current head gets one attempt of its own. */
  prMergeOnNewHead?: boolean;
}

/**
 * A reply or a thread resolution an agent has asked for, recorded against the
 * run rather than sent. Agents never write to a pull request: the PR node
 * drains this at the end of the round, so everything here can still be dropped.
 */
export interface PrQueuedWrite {
  id: string;
  /**
   * "comment" is a pull-request comment of its own: either an answer to
   * something with no thread (a top-level comment, a review body), which carries
   * the id it answers, or the round's own general comment, which has no target.
   */
  /** "artifact" is a report with images (publish_pr_artifact): targetId is its name, body its Markdown. */
  kind: "reply" | "resolve" | "comment" | "artifact";
  targetId: string;
  body?: string | null;
  path?: string | null;
  line?: number | null;
  queuedAt: string;
  /** True while the write is held for a request, also before the request exists (the PR node makes it when it next runs). */
  held?: boolean;
  /** Set when the work item asks before this goes out: the request a person decides. */
  requestId?: string | null;
  requestState?: "pending" | "approved" | "rejected" | "stale" | "withdrawn" | null;
}

/** Aggregate CI verdict for a PR's head commit (mirrors RemotePrCiStatus). */
export type RemotePrCiStatus = "None" | "Pending" | "Passed" | "Failed";

/**
 * One failing check on a PR's head commit — a check run, or a commit status
 * flattened into the same shape. `summary` is the provider's own check output,
 * truncated server-side; `url` links to the full run.
 */
export interface RemotePrCheck {
  name: string;
  conclusion: string;
  url: string | null;
  summary: string | null;
  /** Handle the agent's get_ci_log tool takes; null when the check has no fetchable log. */
  checkId: string | null;
}

/** One entry in a PR's conversation (issue comment, review comment, or review). */
export interface RemotePrConversationEntry {
  kind: "comment" | "review_comment" | "review";
  author: string;
  body: string;
  createdAt: string;
  /** Review verdict (APPROVED / CHANGES_REQUESTED / …) when kind === "review". */
  state: string | null;
}

/** Full point-in-time PR view, persisted per run and rendered by the feedback UI. */
export interface RemotePrSnapshot {
  title: string | null;
  body: string | null;
  state: string;
  merged: boolean;
  mergeable: boolean | null;
  mergeableState: string | null;
  ci: RemotePrCiStatus;
  /** The checks behind a `Failed` verdict; absent on snapshots polled before they were captured. */
  failedChecks?: RemotePrCheck[] | null;
  approved: boolean;
  changesRequested: boolean;
  conversation: RemotePrConversationEntry[];
  fetchedAt: string;
}

export interface EventLogEntry {
  /** The event's id: its place in the run's timeline, and the cursor the events page reads after. */
  id: number;
  runId: string;
  eventType: string;
  nodeId: string | null;
  payload: string;
  timestamp: string;
  nodeLabel?: string;
  runNodeId: string | null;
  /** The named edge a human chose, when the event records that choice. */
  edgeName?: string | null;
}

export interface EventLogPage {
  entries: EventLogEntry[];
  nextCursor: number;
  hasMore: boolean;
}

/** A test that failed in an execution, with its failure message when the report gave one. */
export interface RunCheckFailedTest {
  name: string;
  message: string | null;
}

/** A test that passed in some attempts at the tree and failed in others. */
export interface RunCheckFlakyTest {
  name: string;
  /** How often it failed, e.g. `failed 1/3`. */
  description: string;
  message: string | null;
}

/** One attempt at running a check, as the run's Checks section lists it. */
export interface RunCheckExecution {
  id: string;
  check: string;
  treeHash: string;
  attempt: number;
  /** queued, running, passed, failed, cancelled, or error (it could not be run at all). */
  state: string;
  error: string | null;
  supersededById: string | null;
  startedAt: string;
  endedAt: string | null;
  durationSeconds: number | null;
  exitCode: number | null;
  /** Why the test report could not be read; the state stands regardless. */
  reportError: string | null;
  /** The tests in its report; null when it has none. */
  testCounts: { passed: number; failed: number; skipped: number } | null;
  failedTests: RunCheckFailedTest[];
  /** How the finished attempts at its tree did, e.g. `passed 2/3`; null when none finished. */
  attempts: string | null;
  /** How many attempts at its tree finished. */
  attemptCount: number;
  flakyTests: RunCheckFlakyTest[];
  /** The warnings about the tests at its tree: its flaky tests. */
  warnings: string[];
  /** How far a running execution's log has got; null for one that is not running. */
  lineCount: number | null;
  lastLine: string | null;
}

/** One check of a request to run checks, and the executions that answered it. */
export interface RunCheckRequestEntry {
  check: string;
  treeHash: string;
  /** A stored result for the tree answered it; nothing ran. */
  cached: boolean;
  /** It joined an execution already running for the tree. */
  joined: boolean;
  executionIds: string[];
}

/** A Check node, an agent's run_checks or a test command the agent typed starting checks, at the event that records it. */
export interface RunCheckRequest {
  eventId: number;
  timestamp: string;
  /** Null when the record could not be read; `error` says why. */
  source: "node" | "agent" | "command" | null;
  /** Why the record of this request could not be read; its checks are then empty. */
  error: string | null;
  checks: RunCheckRequestEntry[];
}

/** A page of a check execution's log, its lines numbered. */
export interface RunCheckLogPage {
  totalLines: number;
  firstLine: number;
  lastLine: number;
  hasMore: boolean;
  text: string;
}

/** What a person should see before merging: a flaky test, or a check definition changed in the branch. */
export interface RunCheckWarning {
  check: string;
  text: string;
}

export interface RunChecksView {
  executions: RunCheckExecution[];
  requests: RunCheckRequest[];
  /** Why the checks at the current tree could not be read; null when they were. No warnings then is not "nothing to warn about". */
  currentError: string | null;
  /** The checks that run only when named. */
  onDemand?: string[];
  warnings: RunCheckWarning[];
  /** Of the checks as they stand: a definition changed in the branch, or one that could not be compared. */
  definitionWarnings: RunCheckWarning[];
}

/** One message of a run's conversation, projected from the event whose id it carries. */
export interface RunConversationMessage {
  id: number;
  runId: string;
  /** The node execution an AI turn came from; null for replies and run events. */
  runNodeId: string | null;
  role: "ai" | "human" | "system";
  name: string;
  text: string;
  timestamp: string;
}

/**
 * A read of a run's conversation. `lastEventId` is the newest event the read
 * covered, message or not: the point the next read goes on from.
 */
export interface RunConversation {
  runId: string;
  messages: RunConversationMessage[];
  lastEventId: number | null;
}

export interface Repository {
  id: string;
  name: string;
  remoteProviderId: string;
  /** Where its issues are when not with the code; null (sent as "") means with the code. */
  issueProviderId?: string | null;
  /** `owner/repo`, or organisation and project, on the issue provider. */
  issueProject?: string | null;
  cloneUrl: string;
  // True when the stored URL carries a credential; the URL itself arrives without it.
  cloneUrlHasCredentials?: boolean;
  /** What work items name the repository by, taken from its clone URL; null when that gives none. */
  address?: string | null;
  defaultBranch: string | null;
  // Custom .env injected into preview processes. Masked in this payload: the
  // server sends only whether one is set, via `hasPreviewEnv`, and `previewEnv` is
  // populated only when submitting. The plaintext comes from the separate
  // `repositoryService.getPreviewEnv`, which agents cannot call.
  previewEnv?: string | null;
  hasPreviewEnv?: boolean;
  /** The package feeds it selects, by name; `missing` once the feed has been deleted. */
  packageFeeds?: RepositoryPackageFeed[];
  /** Previews share one folder per volume across every work item and run, one preview at a time. */
  keepPreviewData?: boolean;
  /** How many of its work items run at once; 0 = unlimited. */
  parallelism?: number;
  /** What a new work item of this repository starts with. */
  defaultWorkItemPermissions?: WorkItemPermissions;
  createdAt: string;
  updatedAt?: string | null;
}

export interface RepositoryPackageFeed {
  name: string;
  missing: boolean;
}

/** What creating or editing a repository sends: its package feed selection by name. */
export type RepositoryInput = Omit<Partial<Repository>, "packageFeeds"> & {
  packageFeeds?: string[];
};

/** Which repository a work item belongs to that names none of this ILD's by address. */
export interface RepositoryQuestion {
  /** The item's address, which no repository here has and the answer replaces; null without one. */
  address: string | null;
  /** This ILD's repository with the stored id, for an item without an address, when an item can name it. */
  suggestedRepositoryId: string | null;
  /** How many other items get the same answer. */
  otherItems: number;
  /** Another ILD works on this board, and may be the one that has the repository. */
  otherIlds: boolean;
  repositories: { id: string; name: string; address: string | null }[];
}

/** A private package feed. Its PAT is write-only: only `patHint` ever comes back. */
export interface PackageFeed {
  id: string;
  name: string;
  feedUrl: string;
  patHint: string;
  createdAt: string;
  updatedAt: string;
  /** Instance-wide: NuGet in run processes will not find the Azure Artifacts credential provider. */
  credentialProviderMissing?: boolean;
}

/** An instance-wide value loop prompts read with `{{Global.<name>}}`. */
export interface GlobalVariable {
  id: string;
  name: string;
  value: string;
  updatedAt: string;
  /** The live loop templates whose latest version uses it. */
  usedBy: { id: string; name: string }[];
}

export type AiRequestState = "pending" | "approved" | "rejected" | "stale" | "withdrawn";

/** What a person may change of a pull request before approving its opening. */
export interface OpenPrEdit {
  title: string;
  description: string;
}

/** What an AI asked a person for, as the requests API shows it (ADR-0048). */
export interface AiRequest {
  id: string;
  kind: string;
  workItemId: string | null;
  /** The repository of the work item it concerns; null when it concerns no work item (a global variable or loop template change a chat or grant asked for). */
  repositoryId: string | null;
  /** The stored repository of its item while nobody has confirmed it, which filters go by. */
  unconfirmedRepositoryId?: string | null;
  /** The current title of the work item it concerns; null when it concerns none or the item could not be read. */
  workItemTitle: string | null;
  requester: {
    kind: "run" | "chat" | "grant";
    id: string;
    detail: string | null;
    /** The work item of the requesting run. */
    workItemId: string | null;
    /** The run step that was running when it asked. */
    runNodeId: string | null;
    /** The sequence of the chat reply it follows. */
    chatReplySequence: number | null;
    /** The chat's owner. */
    ownerName: string | null;
    grantName: string | null;
    /** Whether the person reading can open the requester. */
    linkable: boolean;
    /** The requesting run is on another WorkItem Server, so its item number is not one of this server's. */
    onAnotherServer?: boolean;
  };
  /** What is to be done, by kind. The loop template's `document` only comes when one request is read. */
  payload: Record<string, unknown>;
  /** What a person approved instead of the payload, when they edited it first (a pull request's title and description). */
  approvedPayload?: Record<string, unknown> | null;
  /** What it was asked against, by kind. */
  snapshot: Record<string, unknown> | null;
  /** What the server adds for showing it, by kind. */
  details: Record<string, unknown> | null;
  state: AiRequestState;
  /** Stale because the requester asked again. */
  superseded: boolean;
  decidedBy: { kind: string; name: string } | null;
  decidedAt: string | null;
  /** Why a person rejected it, or why it went stale. */
  reason: string | null;
  outcome: string | null;
  failureMessage: string | null;
  createdAt: string;
}

export type LoopTemplateProposalStatus =
  | "Pending"
  | "Applied"
  | "Rejected"
  | "Stale"
  | "Superseded";

export interface LoopTemplateProposalNodeRef {
  id: string;
  label: string;
  type: string;
}

export interface LoopTemplateProposalEdgeRef {
  sourceLabel: string;
  targetLabel: string;
  edgeType: string;
  name: string | null;
}

/** What a proposal changes in its base version: nodes by id, edges by their ends, type and name. */
export interface LoopTemplateChanges {
  nameChanged: boolean;
  descriptionChanged: boolean;
  recoveryPolicyChanged: boolean;
  nodesAdded: LoopTemplateProposalNodeRef[];
  nodesRemoved: LoopTemplateProposalNodeRef[];
  /** `fields` names what differs: "type", "label" or "config.<key>". */
  nodesChanged: (LoopTemplateProposalNodeRef & { fields: string[] })[];
  edgesAdded: LoopTemplateProposalEdgeRef[];
  edgesRemoved: LoopTemplateProposalEdgeRef[];
}

/** One edit of an Edit List, as the server parsed it. */
export type LoopTemplateEdit =
  | { op: "editNodeField"; nodeId: string; field: string; oldString: string; newString: string }
  | { op: "setNodeField"; nodeId: string; field: string; value: string }
  | { op: "editFile"; oldString: string; newString: string };

/**
 * An agent's proposed whole new document or Edit List for a saved loop template,
 * made against `baseVersion`, which was its latest version then. Only a human saves
 * or rejects it; once the template has a newer version it is Stale and closed.
 */
export interface LoopTemplateProposal {
  id: string;
  templateId: string;
  /** Null once the template was deleted. */
  templateName: string | null;
  templateExists: boolean;
  baseVersion: number;
  latestVersion: number | null;
  rationale: string;
  status: LoopTemplateProposalStatus;
  /** An Applied proposal was saved after edits in the Loop Editor. */
  editedBeforeSave: boolean;
  appliedVersion: number | null;
  rejectionReason: string | null;
  createdAt: string;
  decidedAt: string | null;
  createdByLoopRunId: string | null;
  /** The loop run step that was running when it was made; places its card in the Action tab. */
  createdByRunNodeId: string | null;
  createdByChatSessionId: string | null;
  createdByExternalGrantId?: string | null;
  /** The sequence of the chat reply its card follows. */
  chatReplySequence: number | null;
  /**
   * Where it came from while that still exists: a run (with its work item) or a
   * chat; "deleted" once it does not. A chat is linkable only for its owner.
   */
  source: {
    kind: "run" | "chat" | "external" | "deleted";
    workItemId: string | null;
    chatSessionId: string | null;
    /** The external-agent grant, when kind is "external". */
    grantId?: string | null;
    grantName?: string | null;
    linkable: boolean;
  };
  /** Against the base version; null once that version no longer exists. */
  changes: LoopTemplateChanges | null;
  /** The Edit List it was made from, as the server parsed it; null for a whole document. */
  edits: LoopTemplateEdit[] | null;
  /** The whole proposed ild-loop-template/v2 document; only when read one by one. */
  document?: string | null;
}

export interface RemoteProvider {
  id: string;
  name: string;
  type: string;
  baseUrl: string;
  apiKey: string;
  hasApiKey?: boolean;
  isDefault: boolean;
  /** With `commitEmail`, what runs in this provider's repositories commit under. */
  commitName?: string | null;
  commitEmail?: string | null;
  createdAt: string;
  updatedAt?: string | null;
}

/** Settings' commit identity, empty when none is saved, and the one used instead. */
export interface CommitIdentitySetting {
  name: string;
  email: string;
  fallback: { name: string; email: string };
}

export type ConnectionTestOutcome =
  | "Ok"
  | "Unreachable"
  | "MissingApiKey"
  | "InvalidApiKey"
  | "AccessDenied"
  | "NotFound"
  | "BranchMissing"
  | "Misconfigured"
  | "Error";

export interface ConnectionTestResult {
  ok: boolean;
  outcome: ConnectionTestOutcome;
  message: string;
  detail: string | null;
}

export interface WorkItemServerConfig {
  url?: string | null;
  apiKey?: string | null;
  hasApiKey?: boolean;
  pollIntervalSeconds: number;
  graceIntervalSeconds: number;
}

/** One line of the storage overview. A null size was not measured; it is never estimated. */
export interface StorageEntry {
  key: string;
  label: string;
  repositoryId: string | null;
  repositoryName: string | null;
  bytes: number | null;
  incomplete: boolean;
}

export interface StorageCategory {
  key: string;
  label: string;
  bytes: number | null;
  incomplete: boolean;
  entries: StorageEntry[];
}

/** A database's size as it reports it. A null size is unknown, never estimated. */
export interface StorageDatabase {
  key: string;
  label: string;
  bytes: number | null;
}

export interface StorageOverview {
  categories: StorageCategory[];
  databases: StorageDatabase[];
}

export type BackupDatabaseKey = "core" | "workitems";

/** The automatic backup a restore took of the data it replaced. */
export interface PreRestoreBackup {
  createdAt: string;
  bytes: number;
}

export interface DatabaseBackupStatus {
  available: boolean;
  /** Why the database cannot be backed up here; present when it is not available. */
  reason?: string | null;
  preRestoreBackup?: PreRestoreBackup | null;
}

export interface BackupStatus {
  databases: Record<BackupDatabaseKey, DatabaseBackupStatus>;
  secretKeyConfigured: boolean;
  minPassphraseLength: number;
}

export interface RestoreResult {
  /** True when ILD's own data was restored: the instance restarts to apply it. */
  restarting: boolean;
}

export interface RemoteProviderTypeOption {
  type: string;
}

export interface AiProvider {
  id: string;
  name: string;
  type: string;
  baseUrl: string;
  apiKey: string;
  hasApiKey?: boolean;
  /** The model its settings name; blank leaves it to the CLI. */
  model: string;
  /** The CLI's own settings as one JSON object, under the CLI's own names. */
  settings: string | null;
  /** What the update could not convert into {@link settings}, as it was stored. */
  settingsProblem?: string | null;
  /** Why nothing is started with these settings. */
  launchProblem?: string | null;
  /** The entries no launch is given, as ILD sets them itself. */
  notUsed?: string[];
  /** Counts all the provider's agents together; 0 is unlimited. */
  parallelism: number;
  /** A run or chat turn is launched on it now, so it cannot be deleted. */
  inUse?: boolean;
  /**
   * The "Extra CLI arguments" value extracted from the provider's config blob,
   * which is never returned whole as it can hold secrets.
   */
  extraArgs?: string | null;
  /**
   * How a run reaches this provider's model credential, from its adapter:
   * `gateway` means the agent holds only a placeholder, `read-only-copy` that it
   * is given a copy it can read. Absent when the adapter does not say.
   */
  credentialPath?: CredentialPath | null;
  createdAt: string;
}

/** What `POST /aiproviders` takes beside the provider's own fields, for its first agent. */
export type NewAiProvider = Partial<AiProvider> & { agentName?: string };

/** The settings an agent can have its own value for. */
export type AiAgentSettingName = "settings" | "extraArgs";

/** What work runs on: an entry under an {@link AiProvider}. A null setting is the provider's. */
export interface AiAgent {
  id: string;
  aiProviderId: string;
  providerName: string;
  providerType: string;
  name: string;
  isDefault: boolean;
  parallelism: number | null;
  /** A run or chat turn is using it now, so it cannot be deleted. */
  inUse?: boolean;
  /** The model a launch ends up with; blank leaves it to the CLI. */
  effectiveModel: string;
  /** Only what differs from the provider's {@link AiProvider.settings}. */
  settings: string | null;
  /** What the update could not convert into {@link settings}, as it was stored. */
  settingsProblem?: string | null;
  /** Why nothing is started with these settings. */
  launchProblem?: string | null;
  /** The entries no launch is given, as ILD sets them itself. */
  notUsed?: string[];
  extraArgs: string | null;
  /** Labels AI nodes name to run on this agent; each is held by at most one agent. */
  tags: string[];
  /**
   * What the provider's type declares, from its adapter: the tools it offers,
   * whether a saved tool selection left empty means "no tools" rather than the
   * defaults, whether it can run a call with no tools at all, and its name in
   * user-facing text.
   */
  supportedTools?: AiToolDefinition[];
  emptyToolSelectionMeansNone?: boolean;
  supportsNoTools?: boolean;
  typeDisplayName?: string;
}

/** An agent as saved: a blank setting means it has no value of its own. */
export interface AiAgentInput {
  aiProviderId: string;
  name: string;
  /** True moves the default mark here; left out, a save leaves it where it is. */
  isDefault?: boolean;
  tags: string[];
  parallelism: number;
  /** Left out, the stored value stays; blank removes it. */
  settings?: string;
  extraArgs: string;
}

/** What an agent with some unsaved own values would launch with, merged by the server. */
export interface AiAgentPreview {
  model: string | null;
  settings: string | null;
  notUsed?: string[];
  extraArgs: string | null;
  problems: { field: AiAgentSettingName; message: string }[];
}

export type CredentialPath = "gateway" | "read-only-copy";

/**
 * What a provider type's adapter declares about a model selector: `Required` is
 * part of its connection details (it may be saved blank, but nothing launches
 * without one), `Optional` means blank
 * falls back to whatever the CLI picks itself, and `Unsupported` means the
 * adapter's CLI takes no model and the field is not offered.
 */
export type AdapterModelSupport = "Unsupported" | "Optional" | "Required";

/**
 * How a provider type's CLI signs itself in, for a type with no Base URL or API
 * key. `signInStep` is a Markdown fragment using only `code` and **bold**.
 */
export interface CliAuth {
  cliName: string;
  signInStep: string;
}

export interface AgentAdapterDescriptor {
  type: string;
  modelSupport: AdapterModelSupport;
  /** The type's name in user-facing text. */
  displayName: string;
  /** Null for a type that connects with a Base URL and API key. */
  cliAuth: CliAuth | null;
  canSignIn: boolean;
}

export interface AiToolDefinition {
  key: string;
  label: string;
  description: string;
  defaultEnabled: boolean;
}

export interface ManagedAgentStatus {
  key: string;
  displayName: string;
  /** The npm package the agent comes from; null for one that is downloaded as a release. */
  npmPackage: string | null;
  installedVersion: string | null;
  latestVersion: string | null;
  updateAvailable: boolean;
  error: string | null;
  /** The version a rollback would switch back to, or null when there is none. */
  previousVersion: string | null;
  /** The version rolled back from; automatic updates skip it and anything older. */
  heldVersion: string | null;
  /** The version that installs automatically once its cooldown has passed, when known. */
  autoInstallVersion: string | null;
  /** When {@link autoInstallVersion} has passed its cooldown (an ISO timestamp). */
  autoInstallAfter: string | null;
  /** Whether an install or update is queued or running on the server. */
  installing: boolean;
  /** Why the last install failed, while the agent is still not installed. */
  installError: string | null;
}

/**
 * One AI output-matching rule: if {@link pattern} (a case-insensitive regex)
 * matches the AI output, the node routes to the output named
 * {@link edgeName}. When several rules match, the one matching latest in the
 * output wins (configured order only breaks ties).
 * Stored on an AI node's config as `matchRules`.
 */
export interface AiMatchRule {
  pattern: string;
  edgeName: string;
}

/**
 * One case of a Condition switch: when its predicate ({@link variant} plus the
 * relevant field) holds, the node routes to the output named
 * {@link edgeName}. Cases are evaluated in order and the first match wins; if
 * none match the node takes the switch's default edge. Stored on a Condition
 * node's config as `cases`.
 */
export interface ConditionCase {
  variant: string;
  subject: string;
  pattern: string;
  tag: string;
  edgeName: string;
}

/**
 * One loop variable a Set Variable node writes: its name and the template its
 * value is rendered from. Stored on a Set Variable node's config, in order, as
 * `assignments`.
 */
export interface VariableAssignment {
  name: string;
  value: string;
  /** `append` adds the value on a new line after what the variable holds; absent replaces it. */
  mode?: "replace" | "append";
}

export interface ApiError {
  status: number;
  message: string;
  details?: unknown;
  /** The server's machine-readable reason, when it gave one (`run-pod-lost`). */
  code?: string;
  /** The ILD that holds the work item, when that is why the change was refused. */
  claimedBy?: string;
}

// SignalR payloads (mirror ILD.Data.DTOs.SignalRPayloads).
export interface NodeStateChangedPayload {
  runId: string;
  nodeId: string;
  oldStatus: LoopRunNodeStatus;
  newStatus: LoopRunNodeStatus;
}

export interface LoopRunStateChangedPayload {
  runId: string;
  oldStatus: LoopRunStatus;
  newStatus: LoopRunStatus;
}

/** An event the run has stored: its id is its place in the run's timeline. */
export interface EventLoggedPayload {
  runId: string;
  id: number;
  eventType: string;
  nodeId: string | null;
  runNodeId: string | null;
  timestamp: string;
}

export interface RunHaltedPayload {
  runId: string;
}

export interface WorkItemStateChangedPayload {
  workItemId: string;
  oldStatus: WorkItemStatus;
  newStatus: WorkItemStatus;
}

export interface RequestCreatedPayload {
  requestId: string;
  kind: string;
  workItemId: string | null;
}

export interface RequestDecidedPayload {
  requestId: string;
  kind: string;
  workItemId: string | null;
  state: AiRequestState;
}

export interface ChatUnreadChangedPayload {
  chatSessionId: string;
}

export interface ChatTitleChangedPayload {
  chatSessionId: string;
}

export interface ChatActivityChangedPayload {
  chatSessionId: string;
}

/** A hint that a chat's settings (level, list, tools, creating work items) or its follows changed. */
export interface ChatSettingsChangedPayload {
  chatSessionId: string;
}

/** A hint that one of the user's chat schedules, or one of its firings, changed. */
export interface ChatSchedulesChangedPayload {
  scheduleId: string;
}

export interface HumanFeedbackRequiredPayload {
  workItemId: string;
  reason: string;
}

export interface NodeProgressPayload {
  runId: string;
  nodeId: string;
  line: string;
  /** Monotonic per-run sequence number; used to dedupe the backlog→live handoff. */
  seq: number;
}

/** Background work the agent CLI is waiting for, as the CLI reports it. */
export interface RunBackgroundTask {
  kind: string;
  description: string;
  subagentType?: string | null;
}

export interface BackgroundTasksChangedPayload {
  runId: string;
  nodeId: string;
  /** The whole set now; empty when the work has ended. */
  tasks: RunBackgroundTask[];
}

export interface PrSnapshotChangedPayload {
  runId: string;
}

export interface PrQueueChangedPayload {
  runId: string;
}

export interface PreviewStateChangedPayload {
  workItemId: string;
}

export interface WorkItemRunProgressedPayload {
  workItemId: string;
}

/** An item that depends on another, as the other one lists it. */
export interface WorkItemDependent {
  id: string;
  title: string;
}

export interface WorkItemPrStatusChangedPayload {
  workItemId: string;
}

/** Dropping `workItemId` renumbered every item of the board, in the same order. */
export interface WorkItemBoardReorderedPayload {
  workItemId: string;
}

/** `workItemId` was deleted; `affectedIds` had it as a dependency or dependent. */
export interface WorkItemDeletedPayload {
  workItemId: string;
  affectedIds: string[];
}

/** A dependency on `workItemId` was added or removed. */
export interface DependentsChangedPayload {
  workItemId: string;
}

export interface SchedulerStateChangedPayload {
  isPaused: boolean;
  maxConcurrent: number;
  /** Why this ILD takes no new work from its WorkItem Server; null when it does. */
  serverProblem?: string | null;
}

// ---- Chat (ADR-0010) ----

/** A renderable transcript turn. Mirrors ILD.Data.DTOs.ChatMessageView. */
export interface ChatMessage {
  id: string;
  /** `event` is a system event that started a turn: a followed work item changed. */
  role: "user" | "assistant" | "event";
  content: string;
  interrupted: boolean;
  sequence: number;
  createdAt: string;
}

export type ActorPermissionState = "off" | "ask" | "allow";

export type ActorScope = "own" | "selected" | "all";

/** The three actor permissions and the scope a chat, a grant or a schedule holds. Mirrors ILD.Data.Entities.ActorPermissions. */
export interface ActorPermissions {
  createWorkItems: ActorPermissionState;
  editWorkItems: ActorPermissionState;
  manageRuns: ActorPermissionState;
  scope: ActorScope;
}

/** A grant's permissions with the ids on its selected list. Mirrors ILD.Data.DTOs.ActorPermissionsView. */
export interface ActorPermissionsView {
  permissions: ActorPermissions;
  selectedWorkItemIds: string[];
  /** A chat's override of work item permissions (ADR-0052); absent for a grant. */
  overrideWorkItemPermissions?: boolean;
}

/** One work item on a chat's selected list or follow list; `gone` when it no longer exists. */
export interface ChatListedItem {
  workItemId: string;
  title: string | null;
  status: string | null;
  gone: boolean;
}

/** A change to a chat's settings, shown as a line in its transcript. */
export interface ChatSettingChange {
  id: string;
  setting: string;
  oldValue: string;
  newValue: string;
  at: string;
}

/** A resumed chat session with its transcript. Mirrors ILD.Data.DTOs.ChatSessionView. */
export interface ChatSession {
  id: string;
  name: string | null;
  aiProviderId: string;
  providerType: string;
  tools: string[];
  createdAt: string;
  messages: ChatMessage[];
  /** The turn the server has in flight for this chat, or null when it is idle. */
  activeTurnId: string | null;
  /** The chat's agent has been deleted, so it takes no message. */
  agentMissing?: boolean;
  /** Another agent of its provider type can carry it on. */
  agentReplaceable?: boolean;
  /** The chat's container is still being prepared; messages sent now wait for it. */
  preparing?: boolean;
  /** Why preparing the container failed, or null/absent when it has not. */
  preparationError?: string | null;
  /** What the chat may do and on which work items; absent reads as a new chat's. */
  permissions?: ActorPermissions;
  /** The operator lets the chat merge and comment on a work item whose own permission says ask, without a request (ADR-0052). Absent reads as off. */
  overrideWorkItemPermissions?: boolean;
  /** The chat's selected list, with what each item is now. */
  selectedItems?: ChatListedItem[];
  /** The work items the chat follows: it is woken when their run parks, completes or fails, their status changes to anything but Running or Human Feedback, or they are deleted. */
  followedItems?: ChatListedItem[];
  settingChanges?: ChatSettingChange[];
}

/**
 * The answer to an accepted message: the turn it started. Mirrors
 * ILD.Data.DTOs.ChatSendAcceptedView. Knowing it here is what keeps a sender from
 * holding a placeholder that matches another turn's events.
 */
export interface ChatSendAccepted {
  turnId: string;
}

/**
 * A lightweight history-list row. Mirrors ILD.Data.DTOs.ChatSessionSummaryView.
 */
export interface ChatSessionSummary {
  id: string;
  name: string | null;
  /** What the chat may do, for its permission icon. */
  permissions?: ActorPermissions;
  /** How many work items it follows, for its eye icon. */
  followedCount?: number;
  /** Its override of work item permissions (ADR-0052), for the colour of its ILD flame. */
  overrideWorkItemPermissions?: boolean;
  createdAt: string;
  updatedAt: string | null;
  /** Whether it holds a reply the user has not read. */
  hasUnread?: boolean;
  /** Starred by the user, so the list shows it on top. */
  isFavorite?: boolean;
  /** Waiting on the user: it has a request nobody has decided. */
  needsYou?: boolean;
  /** Whether the server has a turn in flight for it. */
  isBusy?: boolean;
  /** The chat schedule that started it, if one did and still exists. */
  scheduleId?: string | null;
  scheduleName?: string | null;
}

/** Which repositories a scheduled chat may use. */
export type ChatScheduleRepositoryScope = "All" | "Selected" | "None";

/** A chat schedule as its owner saves it. An empty AI tag means the default agent. Mirrors ILD.Data.DTOs.ChatScheduleRequest. */
export interface ChatScheduleInput {
  name: string;
  prompt: string;
  aiTag: string;
  cronExpression: string;
  /** An IANA zone, such as Europe/Oslo. */
  timeZone: string;
  enabled: boolean;
  repositoryScope: ChatScheduleRepositoryScope;
  /** Only with the Selected scope. */
  repositoryIds: string[];
  /**
   * On, every firing is a new turn in the schedule's chat, until that chat is deleted or the AI tag
   * picks another agent; off, every firing starts a new chat.
   */
  continueSession: boolean;
  /** What each chat the schedule starts may do; left out, a saved schedule keeps its own. */
  permissions?: ActorPermissions;
}

/** One firing of a schedule. Mirrors ILD.Data.DTOs.ChatScheduleFiringView. */
export interface ChatScheduleFiring {
  id: string;
  trigger: "Cron" | "RunNow";
  firedAt: string;
  outcome: "Running" | "Completed" | "Failed" | "Stopped" | "Skipped";
  /** Why it was skipped or failed. */
  reason: string | null;
  chatSessionId: string | null;
}

/** A schedule on its owner's list. Mirrors ILD.Data.DTOs.ChatScheduleView. */
export interface ChatSchedule extends Omit<ChatScheduleInput, "aiTag"> {
  id: string;
  aiTag: string | null;
  /** When it fires next, in UTC; null while disabled. */
  nextFireAt: string | null;
  lastFiring: ChatScheduleFiring | null;
  /** The chat its newest firing used; null before its first or once that chat is deleted. */
  latestChatSessionId: string | null;
}

/** The user's schedules, and whether the global scheduler pause holds them. */
export interface ChatScheduleList {
  schedulerPaused: boolean;
  schedules: ChatSchedule[];
}

export interface ChatMessageAppendedPayload {
  chatSessionId: string;
  /** The turn that produced it: a replaced turn still finalizes its own reply. */
  turnId: string;
  message: ChatMessage;
}

export interface ChatTurnProgressPayload {
  chatSessionId: string;
  /** The turn writing this delta. */
  turnId: string;
  delta: string;
}

/** The agent is waiting to retry a temporary provider fault; attempt `attempt` of `maxAttempts` is next. */
export interface ChatTurnRetryingPayload {
  chatSessionId: string;
  turnId: string;
  attempt: number;
  maxAttempts: number;
}

/**
 * A turn started for the chat. `turnId` identifies one run of the agent: a
 * message interrupts rather than queues, so it is what tells a turn's own
 * completion from that of the turn it replaced.
 */
export interface ChatTurnStartedPayload {
  chatSessionId: string;
  turnId: string;
}

export interface ChatPreparedPayload {
  chatSessionId: string;
}

export interface ChatPreparationFailedPayload {
  chatSessionId: string;
  error: string;
}

export interface ChatTurnCompletedPayload {
  chatSessionId: string;
  turnId: string;
  interrupted: boolean;
}

export interface ChatLoopUpdatePayload {
  chatSessionId: string;
  /** A complete `ild-loop-template/v2` document (JSON string) to apply live. */
  document: string;
}

export interface AppSetting {
  key: string;
  value: string;
}

// ---- Network egress filter (ADR-0019) ----

export type NetworkMode = "off" | "monitor" | "whitelist" | "blacklist";
export type NetworkListKind = "Whitelist" | "Blacklist";
export type NetworkDecision = "Allowed" | "Blocked" | "Advisory";

/** One host pattern on the whitelist or blacklist. Mirrors ILD.Data.Entities.NetworkPolicyEntry. */
export interface NetworkPolicyEntry {
  id: string;
  /** An exact host, or a leading-dot suffix covering the domain and every subdomain. */
  host: string;
  listKind: NetworkListKind;
  /** Null applies to every agent launch; set, only to launches of that provider. */
  aiProviderId: string | null;
  /** The installers' scope: applies to toolchain installers alone (global entries apply to them too). */
  installers?: boolean;
  createdAt: string;
}

/** One destination the agent asked the proxy for. Mirrors ILD.Data.Entities.NetworkLogEntry. */
export interface NetworkLogEntry {
  id: string;
  host: string;
  port: number;
  timestamp: string;
  decision: NetworkDecision;
  aiProviderId: string | null;
  /** The toolchain zone (`agents`, `toolchains`, `repo-<id>`, `tool-<id>`) whose installer made the connection. */
  installer?: string | null;
  /** Why ILD refused it when the lists were not the reason: `loopback` or `protected: <name>`. */
  reason?: string | null;
  /** `gateway` for a model call ILD made on a run's behalf through the model gateway; absent for a connection the proxy relayed. */
  via?: string | null;
  /** The run whose launch made the connection; absent for any other launch and for rows from before it was recorded. */
  runId?: string | null;
  /** The chat session whose launch made the connection; absent for any other. */
  chatSessionId?: string | null;
  /** The work item of that run; absent with it. */
  workItemId?: string | null;
}

/**
 * One declared TCP forward: the orchestrator answers on `127.0.0.1:localPort`
 * and relays to `host:port`. Mirrors ILD.Data.Entities.NetworkForwardEntry plus
 * the two live facts the row itself does not carry — what the lists currently
 * say about `host`, and why the local port is not bound when it is not.
 */
export interface NetworkForward {
  id: string;
  name: string;
  host: string;
  port: number;
  localPort: number;
  createdAt: string;
  decision: NetworkDecision;
  listenError: string | null;
}

/** One piece of ILD's own infrastructure the proxy keeps agents away from, with the operator's switch. */
export interface NetworkProtectedDestination {
  id: string;
  name: string;
  hosts: string[];
  addresses: string[];
  /** The address ranges it covers, as the server lists them. */
  ranges: string[];
  enabled: boolean;
}

/** Whether runs and chats can reach the network only through the proxy, and why: `unverified` until a probe in a run has tried to get out, `advisory` when one did. */
export interface NetworkStatus {
  enforcement: "enforced" | "advisory" | "unverified";
  reason: string;
  /** Whether runs and chats sit in containers or pods, as opposed to on ILD's own machine. */
  contained: boolean;
  proxyEnabled: boolean;
  proxyPort: number | null;
  /** The runs (and the chats' shared container) that have a direct route to the network now, which network mode Off gives and a later launch in another mode takes away. */
  directRoutes: DirectRoute[];
}

export interface DirectRoute {
  ownerId: string;
  chat: boolean;
}

/** One host the traffic log shows for a scope over a period, and whether the whitelist already admits it. */
export interface NetworkLogDestination {
  host: string;
  count: number;
  lastSeen: string;
  allowed: boolean;
}

/** One page of the log, newest first; `hasMore` says older rows remain behind it. */
export interface NetworkLogPage {
  entries: NetworkLogEntry[];
  hasMore: boolean;
}

export type NetworkPolicyChangedPayload = Record<string, never>;
export type NetworkLogAppendedPayload = NetworkLogEntry;
export type NetworkLogClearedPayload = Record<string, never>;

/**
 * One line of the backend's own log. `detail` is the exception the line
 * carried, when it carried one.
 */
export interface LogEntry {
  id: number;
  timestamp: string;
  level: string;
  source: string;
  message: string;
  detail?: string | null;
}

export type LogEntryAppendedPayload = LogEntry;

/**
 * One signed-in device. Never carries the session token or its hash — `id` is
 * the session's own key, which is all the revoke calls need.
 *
 * Not a `ChatSession`: this is a login, not a chat transcript.
 */
export interface UserSession {
  id: string;
  createdAt: string;
  lastSeenAt: string;
  expiresAt?: string | null;
  userAgent?: string | null;
  createdFromIp?: string | null;
  isCurrent: boolean;
}

export interface LoopTemplateVersion {
  id: string;
  loopTemplateId: string;
  versionNumber: number;
  createdAt: string;
  nodeCount: number;
  edgeCount: number;
}

export enum ConfigFieldType {
  Text = "Text",
  Number = "Number",
  Toggle = "Toggle",
  Textarea = "Textarea",
  Select = "Select",
}

export interface ConfigFieldDescriptor {
  name: string;
  type: ConfigFieldType;
  label: string;
  required: boolean;
  defaultValue: string | number | boolean | null;
  description: string | null;
  options: string[] | null;
}

/** Per-loop-template analytics rollup (mirrors ILD.Data.DTOs.TemplateAnalytics). */
export interface TemplateAnalytics {
  templateId: string;
  templateName: string;
  totalRuns: number;
  completedRuns: number;
  failedRuns: number;
  cancelledRuns: number;
  /** Completed runs as a fraction (0..1) of terminal runs. */
  successRate: number;
  avgNodeSeconds: number | null;
  onFailureRoutings: number;
  rejectRoutings: number;
  avgHumanFeedbackSeconds: number | null;
  totalInputTokens: number;
  totalOutputTokens: number;
  totalCostUsd: number;
  /** Shell commands agents ran that were a check's command or alias without going through the check shim. */
  checkShimBypasses: number;
}

/**
 * What chats cost: one row for the chats a person started (scheduleId null) and one
 * per chat schedule (mirrors ILD.Data.DTOs.ChatAnalytics).
 */
export interface ChatAnalytics {
  scheduleId: string | null;
  scheduleName: string | null;
  totalTurns: number;
  totalInputTokens: number;
  totalOutputTokens: number;
  totalCostUsd: number;
}

/** Per-agent rollup (mirrors ILD.Data.DTOs.ProviderAnalytics). */
export interface ProviderAnalytics {
  provider: string;
  totalRuns: number;
  totalInputTokens: number;
  totalOutputTokens: number;
  totalCostUsd: number;
}

/** One point in the cost/token/run time series (PeriodStart is a yyyy-MM-dd date). */
export interface AnalyticsSeriesPoint {
  periodStart: string;
  runs: number;
  inputTokens: number;
  outputTokens: number;
  costUsd: number;
}

/** Time-series bucket size. Matches the backend AnalyticsGranularity enum (PascalCase). */
export type AnalyticsGranularity = "Day" | "Week" | "Month" | "Year";

/** Dashboard filter sent to the analytics endpoint. */
export interface AnalyticsFilters {
  from?: string | null;
  to?: string | null;
  provider?: string | null;
  granularity?: AnalyticsGranularity;
}

/** Analytics dashboard payload (mirrors ILD.Data.DTOs.RunAnalyticsOverview). */
export interface RunAnalyticsOverview {
  totalRuns: number;
  totalInputTokens: number;
  totalOutputTokens: number;
  totalCostUsd: number;
  templates: TemplateAnalytics[];
  chats: ChatAnalytics[];
  providers: ProviderAnalytics[];
  series: AnalyticsSeriesPoint[];
  availableProviders: string[];
  granularity: AnalyticsGranularity;
}

/** What the merge endpoint answers: `edge` is set when a refused merge still moved the run along that edge. */
export interface MergePrResult {
  branchDeleted?: boolean;
  warning?: string | null;
  merged?: boolean;
  edge?: string;
  /** The output that carried the run: `edge`, or OnSuccess / OnFailure when that edge is not wired. */
  output?: string;
}

export type ExternalAgentGrantStatus = "active" | "expired" | "revoked";

/** Temporary access an operator handed to an AI session outside ILD. The token is never part of it. */
export interface ExternalAgentGrant {
  id: string;
  name: string;
  permissions: ActorPermissions;
  createdBy: string;
  createdAt: string;
  expiresAt: string;
  lastUsedAt?: string | null;
  lastUsedFrom?: string | null;
  revokedAt?: string | null;
  status: ExternalAgentGrantStatus;
}

/** A created grant with its token, which the server returns this once and never again. */
export interface IssuedExternalAgentGrant {
  grant: ExternalAgentGrant;
  token: string;
}

export type ExternalGrantRequestKind =
  | "workItemEdit"
  | "workItemDelete"
  | "globalVariable"
  | "loopTemplate"
  | "answerRun"
  | "issueComment"
  | "openPr"
  | "merge"
  | "prComment"
  | "createWorkItem"
  | "controlRun";

export interface ExternalGrantRequest {
  kind: ExternalGrantRequestKind;
  id: string;
  /** The loop template for a loopTemplate request, else the work item; null when there is none. */
  target: string | null;
  summary: string;
  rationale?: string | null;
  createdAt: string;
}

export interface ExternalGrantActivity {
  at: string;
  method: string;
  path: string;
  statusCode: number;
  from?: string | null;
}

export interface ExternalAgentGrantDetail {
  grant: ExternalAgentGrant;
  pendingRequests: ExternalGrantRequest[];
  activity: ExternalGrantActivity[];
}

/** Why a live run's branch cannot be renamed (now), as the server names it. */
export type BranchRenameLockReason =
  | "ended"
  | "no-worktree"
  | "pr-open"
  | "existing-branch"
  | "pushed"
  | "origin-unreachable";

/** Whether the current run's branch can be renamed until it is pushed, and the rename waiting or last settled. */
export interface RunBranchRenameState {
  eligible: boolean;
  lockedReason: BranchRenameLockReason | null;
  lockedMessage: string | null;
  pendingBranchName: string | null;
  lastRenameNote: string | null;
  /** Whether {@link lastRenameNote} tells of a dropped request rather than an applied one. */
  lastRenameDropped: boolean;
}

/** The answer to asking for a rename: `pending` when it waits for the next node boundary, otherwise it is done. */
export interface RunBranchRenameResult {
  branchName: string;
  pending: boolean;
  note: string | null;
}

/** A session of the run an agent can continue: the loop's own, or one only an agent terminal used. */
export interface AgentTerminalSession {
  id: string;
  kind: "run" | "terminal";
  updatedAt: string | null;
  /** What the loop calls the session, else the step that used it last; null for a terminal session. */
  name: string | null;
  /** The agent it ran with last; null when that is not known. */
  lastAgent: string | null;
}

export interface AgentTerminalAgent {
  id: string;
  name: string;
  cli: string;
  /** Why its CLI cannot be opened in a terminal; null when it can. */
  unavailableReason: string | null;
  sessions: AgentTerminalSession[];
}

/** What Open agent offers on a run. */
export interface AgentTerminalOptions {
  agents: AgentTerminalAgent[];
  preselectedAgentId: string | null;
  /** Why no terminal opens on the run; null when one does. */
  unavailableReason: string | null;
}

export interface CliSettingChange {
  /** The setting's keys, joined by dots. */
  path: string;
  change: "added" | "changed" | "removed";
  /** Masked by the server when it may be secret; null for an added setting. */
  old: string | null;
  /** Masked likewise; null for a removed setting. */
  new: string | null;
}

/** What a CLI wrote that is not one of its settings. */
export interface CliNotKept {
  name: string;
  reason: string;
  value: string | null;
}

/** What a CLI changed, for the operator to save or discard. */
export interface CliReview {
  id: string;
  /** Why nothing can be saved, such as a file that could not be read. */
  error: string | null;
  changes: CliSettingChange[];
  notKept: CliNotKept[];
  warnings: string[];
  hasChanges: boolean;
}

/** A tool listed in Settings, which every run and chat gets. */
export interface StoreTool {
  id: string;
  name: string;
  kind: StoreToolKind;
  spec: string | null;
  script: string | null;
  binFolder: string;
  state: "Queued" | "Installing" | "Installed" | "Failed";
  /** Whether a version is installed, which runs get whatever `state` says. */
  installed: boolean;
  version: string | null;
  error: string | null;
  log: string | null;
  /** Where the tool is in a run or chat, the same for every version. */
  path: string;
  /** Disk space of the installed version; null when not measured. */
  bytes: number | null;
  /** Replaced versions the store still holds; `bytes` is what they take, null when not all are measured. */
  older: { count: number; bytes: number | null } | null;
}

/** A version ILD installed into the store by itself. */
export interface StoreInventoryItem {
  name: string;
  version: string;
  /** Of a repository tool: who asked for it, null for a repository this ILD does not have. */
  repository: string | null;
  bytes: number | null;
  /** When it was last used; null when that is not known. */
  askedAt: string | null;
  /** Runs have moved on from it. */
  replaced: boolean;
  /** From when ILD removes it by itself; null with automatic clean-up off, or when unknown. */
  removedAt: string | null;
  /** From when a clean-up started by hand removes it; null when unknown. */
  cleanUpFrom: string | null;
}

/** The tool settings in effect, as the page's texts need them. */
export interface StoreToolSettings {
  toolsAutoUpdate: boolean;
  agentsAutoUpdate: boolean;
  /** Whether languages and repository tools move to newer versions. */
  followsNewVersions: boolean;
  /** `0` when nothing is removed by itself. */
  unusedDays: number;
  /** By setting key, the environment variable that is set but overridden by the saved value. */
  overridden: Record<string, string>;
}

export interface StoreToolList {
  enabled: boolean;
  tools: StoreTool[];
  languages: StoreInventoryItem[];
  repositoryTools: StoreInventoryItem[];
  agents: StoreInventoryItem[];
  /** The oldest reading shown; null when the store was not read yet. */
  readAt: string | null;
  totalBytes: number;
  /** Something was never measured, so the total leaves it out. */
  totalIncomplete: boolean;
  /** The clean-up started by hand last; null before the first. */
  cleanUp: StoreCleanUp | null;
  settings: StoreToolSettings;
}

export interface StoreCleanUp {
  running: boolean;
  finishedAt: string | null;
  removed: number;
  freedBytes: number;
  /** What was removed, each once. */
  removedNames: string[];
  /** What failed, also when something was removed all the same. */
  error: string | null;
}

export type StoreToolKind = "ByName" | "ByScript";

export interface StoreToolDefinition {
  kind: StoreToolKind;
  name?: string;
  spec?: string;
  script?: string;
  binFolder?: string;
}
