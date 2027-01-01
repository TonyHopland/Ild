import { api } from "./api";
import { resetChatSettingsWrites } from "./chatSettingsWrites";
import { loopTemplateFromRequest, requestService, requestStateOf } from "./requests";
import type { NeedsYouParked } from "../utils/needsYou";
import {
  User,
  WorkItem,
  WorkItemDependent,
  WorkItemStatus,
  WorkItemPermissions,
  WorkItemHistoryEntry,
  WorkItemAttachment,
  AttachmentLimits,
  RunHostInfo,
  LoopTemplate,
  NodeOutput,
  AgentTerminalOptions,
  ContainerStats,
  LoopRun,
  TurnVariableChange,
  Repository,
  RepositoryInput,
  RepositoryQuestion,
  PackageFeed,
  StoreTool,
  StoreToolDefinition,
  StoreToolList,
  GlobalVariable,
  AiRequest,
  LoopTemplateProposal,
  LoopTemplateProposalStatus,
  RemoteProvider,
  CommitIdentitySetting,
  RemoteProviderTypeOption,
  ConnectionTestResult,
  CliReview,
  AiAgent,
  AiAgentInput,
  AiAgentPreview,
  AiAgentSettingName,
  AiProvider,
  NewAiProvider,
  ChatListedItem,
  ChatSession,
  ChatSendAccepted,
  ChatSessionSummary,
  ActorPermissions,
  ChatSchedule,
  ChatScheduleFiring,
  ChatScheduleInput,
  ChatScheduleList,
  LoopTemplateVersion,
  EventLogPage,
  RunChecksView,
  RunCheckLogPage,
  RunConversation,
  AgentAdapterDescriptor,
  ConfigFieldDescriptor,
  ManagedAgentStatus,
  LoopNode,
  LoopNodeEdge,
  MergePrResult,
  PullBranchResult,
  BranchNameCheck,
  RunBranchRenameState,
  RunBranchRenameResult,
  WorkItemListFilter,
  WorkItemPage,
  WorkItemPageQuery,
  LoopRunSessionPreview,
  WorktreePreview,
  WorktreePreviewLog,
  WorktreePreviewServiceConfig,
  WorktreeFiles,
  WorktreeCommits,
  WorktreeDiffRange,
  WorktreeFileContent,
  WorktreeFileSaveRequest,
  AppSetting,
  UserSession,
  WorkItemServerConfig,
  StorageOverview,
  BackupDatabaseKey,
  BackupStatus,
  RestoreResult,
  RunAnalyticsOverview,
  AnalyticsFilters,
  NetworkForward,
  NetworkProtectedDestination,
  NetworkListKind,
  NetworkLogDestination,
  NetworkLogPage,
  NetworkPolicyEntry,
  NetworkStatus,
  LogEntry,
} from "../types";

interface BackendLoginResponse {
  token: string;
  username: string;
  /** Absent when the absolute-expiry setting is disabled. */
  expiresAt?: string | null;
  usesEnvironmentPassword: boolean;
}

function pageQuery(opts?: { skip?: number; take?: number }): string {
  if (!opts) return "";
  const params: string[] = [];
  if (opts.skip !== undefined) params.push(`skip=${opts.skip}`);
  if (opts.take !== undefined) params.push(`take=${opts.take}`);
  return params.length ? `?${params.join("&")}` : "";
}

/** `params` plus a diff range's from/to, each only when set, as a query string ("" when empty). */
function diffRangeQuery(params: string[], range?: WorktreeDiffRange): string {
  const all = [...params];
  if (range?.from) all.push(`from=${encodeURIComponent(range.from)}`);
  if (range?.to) all.push(`to=${encodeURIComponent(range.to)}`);
  return all.length ? `?${all.join("&")}` : "";
}

/** The most a skip/take list endpoint returns for one request. */
const LIST_PAGE_MAX = 500;

/** Every item of a skip/take list, read page by page past the server's per-request cap. */
async function readEveryPage<T>(
  getPage: (opts: { skip: number; take: number }) => Promise<T[]>,
): Promise<T[]> {
  const all: T[] = [];
  for (;;) {
    const page = await getPage({ skip: all.length, take: LIST_PAGE_MAX });
    all.push(...page);
    if (page.length < LIST_PAGE_MAX) return all;
  }
}

function listFilterParams(filter: WorkItemListFilter): URLSearchParams {
  const params = new URLSearchParams();
  if (filter.search?.trim()) params.set("search", filter.search);
  if (filter.repositoryId) params.set("repositoryId", filter.repositoryId);
  for (const tag of filter.tags ?? []) params.append("tags", tag);
  return params;
}

const tokenListeners = new Set<(token: string | null) => void>();
const signingOutListeners = new Set<() => Promise<void>>();
const signingOutWaitMs = 1_000;

// Not waited for without end: SignalR's stop() waits for a connection attempt in progress, which may stall.
function stopBeforeSigningOut(): Promise<unknown> {
  return Promise.race([
    Promise.allSettled([...signingOutListeners].map((stop) => stop())),
    new Promise((resolve) => setTimeout(resolve, signingOutWaitMs)),
  ]);
}

function notifyTokenListeners(token: string | null) {
  // Signed out: what the person was still saving in a chat's settings is neither shown to nor sent as the next one.
  if (token === null) resetChatSettingsWrites();
  tokenListeners.forEach((cb) => {
    try {
      cb(token);
    } catch {
      /* never throw out of a listener */
    }
  });
}

export const ENV_PASSWORD_WARNING_DISMISSED_KEY = "env_password_warning_dismissed";

export const authService = {
  login: async (username: string, password: string): Promise<{ user: User; token: string }> => {
    const response = await api.post<BackendLoginResponse>("/auth/login", {
      username,
      password,
    });
    if (!response?.token) {
      throw { status: 401, message: "Invalid credentials" };
    }
    return {
      token: response.token,
      user: {
        id: response.username,
        username: response.username,
        createdAt: new Date().toISOString(),
        usesEnvironmentPassword: response.usesEnvironmentPassword,
      },
    };
  },

  logout: async (): Promise<void> => {
    // The server closes this session's connections when told: one still open would reconnect with the ended token.
    await stopBeforeSigningOut();
    try {
      await api.post("/auth/logout", {});
    } catch {
      // ignore — token may already be invalid
    }
    localStorage.removeItem("auth_token");
    localStorage.removeItem("auth_user");
    notifyTokenListeners(null);
  },

  getMe: async (): Promise<User> => {
    return api.get<User>("/auth/me");
  },

  getToken: (): string | null => {
    return localStorage.getItem("auth_token");
  },

  getUser: (): User | null => {
    const userStr = localStorage.getItem("auth_user");
    if (!userStr) return null;
    try {
      return JSON.parse(userStr) as User;
    } catch {
      return null;
    }
  },

  setAuth: (user: User, token: string): void => {
    // A new sign-in shows the warning again, also in a tab that dismissed it before signing out.
    sessionStorage.removeItem(ENV_PASSWORD_WARNING_DISMISSED_KEY);
    localStorage.setItem("auth_token", token);
    localStorage.setItem("auth_user", JSON.stringify(user));
    notifyTokenListeners(token);
  },

  clearAuth: (): void => {
    localStorage.removeItem("auth_token");
    localStorage.removeItem("auth_user");
    notifyTokenListeners(null);
  },

  /**
   * Subscribe to auth token changes (login/logout). Returns an unsubscribe
   * function. Used by hooks that need to reconnect when the token changes.
   */
  onTokenChange: (cb: (token: string | null) => void): (() => void) => {
    tokenListeners.add(cb);
    return () => {
      tokenListeners.delete(cb);
    };
  },

  /** Run and awaited by `logout` before the server is told. Returns an unsubscribe function. */
  onSigningOut: (stop: () => Promise<void>): (() => void) => {
    signingOutListeners.add(stop);
    return () => {
      signingOutListeners.delete(stop);
    };
  },

  /** Changes the password and signs the user's other sessions out. */
  changePassword: async (currentPassword: string, newPassword: string): Promise<void> => {
    await api.post("/auth/change-password", { currentPassword, newPassword });
  },

  /** Every device currently signed in as this user, most recently active first. */
  getSessions: async (): Promise<UserSession[]> => {
    return api.get<UserSession[]>("/auth/sessions");
  },

  /** Signs one other device out. */
  revokeSession: async (id: string): Promise<void> => {
    await api.delete<void>(`/auth/sessions/${id}`);
  },

  /** Signs out every device except this one; resolves to how many were revoked. */
  revokeOtherSessions: async (): Promise<number> => {
    const result = await api.post<{ revoked: number }>("/auth/sessions/revoke-others", {});
    return result?.revoked ?? 0;
  },
};

// Several hooks refetch the same item on one run event. The first call sends at
// once; calls made while it is in flight share the one request queued behind it,
// which is sent after it settles. A call only joins a request that has not been
// sent yet, so its read is never older than the call. Callers get their own
// shallow copy.
const workItemRequests = new Map<
  string,
  { inFlight?: Promise<WorkItem>; queued?: Promise<WorkItem> }
>();

/** What the person agreed to with a move on the taskboard. */
export interface MoveConfirmation {
  confirmRunId?: string;
  confirmRepositoryLimit?: boolean;
}

export const workItemService = {
  getAll: async (opts?: { skip?: number; take?: number }): Promise<WorkItem[]> => {
    return api.get<WorkItem[]>(`/workitems${pageQuery(opts)}`);
  },

  /** Every work item, newest first, read page by page past the server's per-request cap. */
  getEvery: async (): Promise<WorkItem[]> => readEveryPage((opts) => workItemService.getAll(opts)),

  /** Every item in one status, read page by page. */
  getEveryInStatus: async (status: WorkItemStatus): Promise<WorkItem[]> =>
    readEveryPage(
      async (opts) => (await workItemService.getPage({ statuses: [status], ...opts })).items,
    ),

  /** Every item in one status as only what the Needs you number reads of it: no description, runs or permissions. */
  getEveryInStatusBrief: async (status: WorkItemStatus): Promise<NeedsYouParked[]> =>
    readEveryPage(async ({ skip, take }) => {
      const params = new URLSearchParams({
        status,
        skip: String(skip),
        take: String(take),
        brief: "true",
      });
      return (await api.get<{ items: NeedsYouParked[] }>(`/workitems/page?${params}`)).items;
    }),

  /** One taskboard column: a window of the items in any of its statuses under the board filter. */
  getPage: async (query: WorkItemPageQuery): Promise<WorkItemPage> => {
    const params = listFilterParams(query);
    for (const status of query.statuses) params.append("status", status);
    params.set("skip", String(query.skip));
    params.set("take", String(query.take));
    return api.get<WorkItemPage>(`/workitems/page?${params}`);
  },

  /**
   * How many items each status holds under the board filter, keyed by status, with `cannotStart`, the queued
   * ones this ILD cannot start, and `waitingElsewhere`, the ones another ILD holds that wait for a person.
   */
  getCounts: async (filter: WorkItemListFilter): Promise<Record<string, number>> => {
    return api.get<Record<string, number>>(`/workitems/counts?${listFilterParams(filter)}`);
  },

  /** Every tag carried by any work item. */
  getTags: async (): Promise<string[]> => {
    return api.get<string[]>("/workitems/tags");
  },

  /** The tags to offer on the work item form: every item's, most recently used first, without loop names. */
  getTagSuggestions: async (): Promise<string[]> => {
    return api.get<string[]>("/workitems/tags?suggest=true");
  },

  /**
   * The first call sends at once. Calls made while it is in flight share the one
   * request queued behind it, which is sent after it settles, so the result is
   * never read before the call.
   */
  getById: async (id: string): Promise<WorkItem> => {
    const state = workItemRequests.get(id) ?? {};
    workItemRequests.set(id, state);
    const send = (): Promise<WorkItem> => {
      const started: Promise<WorkItem> = api.get<WorkItem>(`/workitems/${id}`).finally(() => {
        if (state.inFlight === started) state.inFlight = undefined;
        if (!state.inFlight && !state.queued && workItemRequests.get(id) === state) {
          workItemRequests.delete(id);
        }
      });
      state.inFlight = started;
      return started;
    };
    let request: Promise<WorkItem>;
    if (!state.inFlight) {
      request = send();
    } else if (state.queued) {
      request = state.queued;
    } else {
      const queued: Promise<WorkItem> = state.inFlight
        .catch(() => {})
        .then(() => {
          state.queued = undefined;
          return send();
        });
      state.queued = queued;
      request = queued;
    }
    return { ...(await request) };
  },

  create: async (data: Partial<WorkItem>): Promise<WorkItem> => {
    return api.post<WorkItem>("/workitems", data);
  },

  update: async (id: string, data: Partial<WorkItem>): Promise<WorkItem> => {
    return api.put<WorkItem>(`/workitems/${id}`, data);
  },

  setPermissions: async (
    id: string,
    permissions: WorkItemPermissions,
  ): Promise<WorkItemPermissions> => {
    return api.put<WorkItemPermissions>(`/workitems/${id}/permissions`, permissions);
  },

  delete: async (id: string): Promise<void> => {
    return api.delete<void>(`/workitems/${id}`);
  },

  /**
   * Advice on a custom branch name while it is being typed: `error` is a name
   * that cannot be saved, `warning` a name something holds, and `state` whether a
   * run would continue or create it. Advisory only — the world moves between here
   * and the run, so the binding check happens when the run starts.
   */
  checkBranchName: async (
    name: string,
    opts?: { repositoryId?: string; workItemId?: string; baseBranchOverride?: string },
  ): Promise<BranchNameCheck> => {
    const params = new URLSearchParams({ name });
    if (opts?.repositoryId) params.set("repositoryId", opts.repositoryId);
    if (opts?.workItemId) params.set("workItemId", opts.workItemId);
    if (opts?.baseBranchOverride) params.set("baseBranchOverride", opts.baseBranchOverride);
    return api.get<BranchNameCheck>(`/workitems/branch-name-check?${params}`);
  },

  /**
   * Whether an issue URL can be saved (`error` says why not) and whether a provider covers it. With `linked`, the address
   * the item already has, only the coverage is looked up.
   */
  checkIssueUrl: async (
    url: string,
    repositoryId: string | null | undefined,
    linked = false,
  ): Promise<{ error: string | null; covered: boolean }> => {
    const params = new URLSearchParams({ url });
    if (repositoryId) params.set("repositoryId", repositoryId);
    if (linked) params.set("linked", "true");
    return api.get<{ error: string | null; covered: boolean }>(
      `/workitems/issue-url-check?${params}`,
    );
  },

  getRuns: async (id: string, opts?: { skip?: number; take?: number }): Promise<LoopRun[]> => {
    return api.get<LoopRun[]>(`/workitems/${id}/runs${pageQuery(opts)}`);
  },

  /** The item's change history, newest first, with each old value paired. */
  getHistory: async (id: string): Promise<WorkItemHistoryEntry[]> => {
    return api.get<WorkItemHistoryEntry[]>(`/workitems/${id}/history`);
  },

  getTurnVariables: async (id: string): Promise<TurnVariableChange[]> => {
    return api.get<TurnVariableChange[]>(`/workitems/${id}/turn-variables`);
  },

  linkPr: async (id: string, prUrl: string): Promise<void> => {
    return api.post<void>(`/workitems/${id}/link-pr`, { prUrl });
  },

  // An empty address unlinks. A refusal comes back as the server's error message.
  linkIssue: async (id: string, issueUrl: string): Promise<void> => {
    return api.post<void>(`/workitems/${id}/link-issue`, { issueUrl });
  },

  // Every answer names the run it answers, the one the dialog is showing: the
  // server refuses an answer for any run but the one waiting on it. With the run
  // node the person is looking at, it also refuses one for an earlier question.
  humanFeedbackInput: async (
    id: string,
    runId: string,
    input: string,
    runNodeId?: string,
  ): Promise<void> => {
    return api.post<void>(`/workitems/${id}/human-feedback/input`, { runId, runNodeId, input });
  },

  humanFeedbackReject: async (
    id: string,
    runId: string,
    input?: string,
    runNodeId?: string,
  ): Promise<void> => {
    return api.post<void>(
      `/workitems/${id}/human-feedback/reject`,
      input ? { runId, runNodeId, input } : { runId, runNodeId },
    );
  },

  humanFeedbackEdge: async (
    id: string,
    runId: string,
    name: string,
    input: string,
    runNodeId?: string,
  ): Promise<void> => {
    return api.post<void>(`/workitems/${id}/human-feedback/edge`, {
      runId,
      runNodeId,
      name,
      input,
    });
  },

  mergePr: async (id: string, deleteBranch: boolean): Promise<MergePrResult> => {
    return api.post<MergePrResult>(`/workitems/${id}/pr/merge`, { deleteBranch });
  },

  pushBranch: async (id: string): Promise<{ branch: string }> => {
    return api.post<{ branch: string }>(`/workitems/${id}/push-branch`, {});
  },

  pullBranch: async (id: string): Promise<PullBranchResult> => {
    return api.post<PullBranchResult>(`/workitems/${id}/pull-branch`, {});
  },

  cleanupToDone: async (id: string): Promise<void> => {
    return api.post<void>(`/workitems/${id}/cleanup-to-done`, {});
  },

  cleanupToBacklog: async (id: string): Promise<void> => {
    return api.post<void>(`/workitems/${id}/cleanup-to-backlog`, {});
  },

  transition: async (
    id: string,
    targetStatus: string,
    confirmation?: MoveConfirmation,
  ): Promise<void> => {
    return api.post<void>(`/workitems/${id}/transition`, { targetStatus, ...confirmation });
  },

  /**
   * Starts a Ready item now, past its repository's parallelism limit but not past
   * the concurrency cap, and returns it as the server now holds it.
   */
  startAnyway: async (id: string): Promise<WorkItem> => {
    return api.post<WorkItem>(`/workitems/${id}/start`, {});
  },

  getRepositoryQuestion: async (id: string): Promise<RepositoryQuestion> => {
    return api.get<RepositoryQuestion>(`/workitems/${id}/repository-question`);
  },

  /** Answers it for every item the question counted; `replacedAddress` is the one it named. */
  confirmRepository: async (
    id: string,
    repositoryId: string,
    replacedAddress: string | null,
  ): Promise<{ written: number }> => {
    return api.post<{ written: number }>(`/workitems/${id}/repository-question`, {
      repositoryId,
      replacedAddress,
    });
  },

  /** Moves an item to a status and reads it back as the server now holds it. */
  moveTo: async (
    id: string,
    targetStatus: string,
    confirmation?: MoveConfirmation,
  ): Promise<WorkItem> => {
    await (confirmation
      ? workItemService.transition(id, targetStatus, confirmation)
      : workItemService.transition(id, targetStatus));
    return workItemService.getById(id);
  },

  /**
   * Places an item where it was dropped on the board, between the cards directly
   * above and below the drop spot in its column, moving it into that column's
   * `targetStatus` when it came from another, and reads it back.
   */
  reorder: async (
    id: string,
    spot: { aboveId?: string; belowId?: string; targetStatus?: string } & MoveConfirmation,
  ): Promise<WorkItem> => {
    return api.post<WorkItem>(`/workitems/${id}/reorder`, spot);
  },

  getDependencies: async (
    id: string,
    opts?: { skip?: number; take?: number },
  ): Promise<WorkItem[]> => {
    return api.get<WorkItem[]>(`/workitems/${id}/dependencies${pageQuery(opts)}`);
  },

  getDependents: async (id: string): Promise<WorkItemDependent[]> => {
    return api.get<WorkItemDependent[]>(`/workitems/${id}/dependents`);
  },

  addDependency: async (id: string, dependencyId: string): Promise<void> => {
    return api.post<void>(`/workitems/${id}/dependencies`, { dependencyId });
  },

  removeDependency: async (id: string, dependencyId: string): Promise<void> => {
    return api.delete<void>(`/workitems/${id}/dependencies/${dependencyId}`);
  },

  /** Makes the run's lost pod again, without running a node or messaging the AI. `restored` is false when the pod was already there. */
  restorePod: async (id: string): Promise<{ restored: boolean; message: string }> => {
    return api.post<{ restored: boolean; message: string }>(`/workitems/${id}/restore-pod`, {});
  },

  getPreview: async (id: string): Promise<WorktreePreview> => {
    return api.get<WorktreePreview>(`/workitems/${id}/preview`);
  },

  startPreview: async (
    id: string,
    request?: {
      profileName?: string;
      skipInstall?: boolean;
      publicHost?: string;
      portOverrides?: Record<string, number>;
      /** False answers with the start's first progress and lets it run on; true waits until it settles. */
      wait?: boolean;
    },
  ): Promise<WorktreePreview> => {
    return api.post<WorktreePreview>(`/workitems/${id}/preview/start`, request ?? {});
  },

  stopPreview: async (id: string): Promise<WorktreePreview> => {
    return api.post<WorktreePreview>(`/workitems/${id}/preview/stop`, {});
  },

  startPreviewService: async (
    id: string,
    service: string,
    request?: {
      /** The profile to start it from while nothing runs; the running preview's own wins. */
      profileName?: string;
      portOverrides?: Record<string, number>;
      startDependencies?: boolean;
    },
  ): Promise<WorktreePreview> => {
    return api.post<WorktreePreview>(
      `/workitems/${id}/preview/services/${encodeURIComponent(service)}/start`,
      request ?? {},
    );
  },

  stopPreviewService: async (id: string, service: string): Promise<WorktreePreview> => {
    return api.post<WorktreePreview>(
      `/workitems/${id}/preview/services/${encodeURIComponent(service)}/stop`,
      {},
    );
  },

  getPreviewServiceConfig: async (
    id: string,
    service: string,
  ): Promise<WorktreePreviewServiceConfig> => {
    return api.get<WorktreePreviewServiceConfig>(
      `/workitems/${id}/preview/services/${encodeURIComponent(service)}/config`,
    );
  },

  updatePreviewServiceConfig: async (
    id: string,
    service: string,
    config: string,
  ): Promise<WorktreePreviewServiceConfig> => {
    return api.put<WorktreePreviewServiceConfig>(
      `/workitems/${id}/preview/services/${encodeURIComponent(service)}/config`,
      { config },
    );
  },

  getPreviewLogs: async (id: string, service: string): Promise<WorktreePreviewLog> => {
    return api.get<WorktreePreviewLog>(
      `/workitems/${id}/preview/logs?service=${encodeURIComponent(service)}`,
    );
  },

  /** The run branch's own commits, for choosing which of them the Files tab diffs. */
  getFileCommits: async (id: string): Promise<WorktreeCommits> => {
    return api.get<WorktreeCommits>(`/workitems/${id}/files/commits`);
  },

  getFiles: async (id: string, range?: WorktreeDiffRange): Promise<WorktreeFiles> => {
    return api.get<WorktreeFiles>(`/workitems/${id}/files${diffRangeQuery([], range)}`);
  },

  getFileContent: async (
    id: string,
    path: string,
    range?: WorktreeDiffRange,
  ): Promise<WorktreeFileContent> => {
    return api.get<WorktreeFileContent>(
      `/workitems/${id}/files/content${diffRangeQuery([`path=${encodeURIComponent(path)}`], range)}`,
    );
  },

  /** The file's bytes exactly as they are on disk in the worktree. */
  downloadFile: async (id: string, path: string): Promise<Blob> => {
    return api.getBlob(`/workitems/${id}/files/raw?path=${encodeURIComponent(path)}`);
  },

  saveFileContent: async (
    id: string,
    path: string,
    content: string,
    range?: WorktreeDiffRange,
  ): Promise<WorktreeFileContent> => {
    const body: WorktreeFileSaveRequest = { path, content };
    return api.put<WorktreeFileContent>(
      `/workitems/${id}/files/content${diffRangeQuery([], range)}`,
      body,
    );
  },

  /**
   * Attach one file. The route takes up to ten per request, but a caller that
   * sends them one at a time knows exactly which files landed when a batch
   * fails partway, and never holds more than one file in memory.
   */
  uploadAttachment: async (id: string, file: File): Promise<WorkItemAttachment[]> => {
    const form = new FormData();
    form.append("files", file, file.name);
    return api.postForm<WorkItemAttachment[]>(`/workitems/${id}/attachments`, form);
  },

  downloadAttachment: async (id: string, attachmentId: string): Promise<Blob> => {
    return api.getBlob(`/workitems/${id}/attachments/${attachmentId}`);
  },

  deleteAttachment: async (id: string, attachmentId: string): Promise<void> => {
    return api.delete<void>(`/workitems/${id}/attachments/${attachmentId}`);
  },
};

export const loopTemplateService = {
  getAll: async (opts?: {
    skip?: number;
    take?: number;
    includeArchived?: boolean;
  }): Promise<LoopTemplate[]> => {
    const params = new URLSearchParams();
    if (opts?.skip !== undefined) params.set("skip", String(opts.skip));
    if (opts?.take !== undefined) params.set("take", String(opts.take));
    if (opts?.includeArchived) params.set("includeArchived", "true");
    const qs = params.toString();
    return api.get<LoopTemplate[]>(`/looptemplates${qs ? "?" + qs : ""}`);
  },

  /** Every live loop template, read page by page past the server's per-request cap. */
  getEvery: async (): Promise<LoopTemplate[]> =>
    readEveryPage((opts) => loopTemplateService.getAll(opts)),

  getById: async (id: string): Promise<LoopTemplate> => {
    return api.get<LoopTemplate>(`/looptemplates/${id}`);
  },

  create: async (data: Partial<LoopTemplate>): Promise<{ id: string }> => {
    return api.post<{ id: string }>("/looptemplates", data);
  },

  /**
   * Saves the next version. Naming the request the loop was reviewed from approves
   * it when it still can be; `requestApplied` says whether it was.
   */
  update: async (
    id: string,
    data: Partial<LoopTemplate> & { fromRequestId?: string | null },
  ): Promise<{ id: string; version: number; requestApplied: boolean }> => {
    return api.put<{ id: string; version: number; requestApplied: boolean }>(
      `/looptemplates/${id}`,
      data,
    );
  },

  delete: async (id: string): Promise<void> => {
    return api.delete<void>(`/looptemplates/${id}`);
  },

  validate: async (data: unknown): Promise<{ valid: boolean; errors: string[] }> => {
    return api.post<{ valid: boolean; errors: string[] }>("/looptemplates/validate", data);
  },

  /** The outputs each node type always holds, keyed by node type. */
  getNodeOutputs: async (): Promise<Record<string, NodeOutput[]>> => {
    return api.get<Record<string, NodeOutput[]>>("/looptemplates/node-outputs");
  },

  /** Upgrades an exported loop file written in an older format to the current one. */
  upgradeDocument: async (document: string): Promise<{ document: string }> => {
    return api.post<{ document: string }>("/looptemplates/upgrade-document", { document });
  },

  clone: async (id: string, newName: string): Promise<{ id: string }> => {
    return api.post<{ id: string }>(
      `/looptemplates/${id}/clone?newName=${encodeURIComponent(newName)}`,
      {},
    );
  },

  getVersions: async (id: string): Promise<LoopTemplateVersion[]> => {
    return api.get<LoopTemplateVersion[]>(`/looptemplates/${id}/versions`);
  },

  getVersionGraph: async (
    id: string,
    versionNumber: number,
  ): Promise<{ nodes: LoopNode[]; edges: LoopNodeEdge[] }> => {
    return api.get<{ nodes: LoopNode[]; edges: LoopNodeEdge[] }>(
      `/looptemplates/${id}/versions/${versionNumber}`,
    );
  },

  archive: async (id: string): Promise<void> => {
    return api.post<void>(`/looptemplates/${id}/archive`, {});
  },

  unarchive: async (id: string): Promise<void> => {
    return api.post<void>(`/looptemplates/${id}/unarchive`, {});
  },
};

/** Events per session preview page: the latest ones first, then earlier ones on request. */
const SESSION_PREVIEW_PAGE = 200;

export const loopRunService = {
  getById: async (id: string): Promise<LoopRun> => {
    return api.get<LoopRun>(`/loopruns/${id}`);
  },

  cancel: async (id: string): Promise<void> => {
    return api.post<void>(`/loopruns/${id}/cancel`, {});
  },

  delete: async (id: string): Promise<void> => {
    return api.delete<void>(`/loopruns/${id}`);
  },

  /** Whether the run's branch can be renamed (until it is pushed), why not, and the rename waiting or last settled. */
  getBranchRename: async (id: string): Promise<RunBranchRenameState> => {
    return api.get<RunBranchRenameState>(`/loopruns/${id}/branch`);
  },

  /**
   * Rename the run's branch; blank goes back to the generated name. The server applies it before the run's next node
   * (`pending`) or at once when the run is parked, and sets the work item's branch name too. Refused with 409 and the
   * reason when the branch is locked or the name taken, 400 for an illegal name.
   */
  renameBranch: async (id: string, branchName: string): Promise<RunBranchRenameResult> => {
    return api.post<RunBranchRenameResult>(`/loopruns/${id}/branch`, { branchName });
  },

  /** Free a finished run's worktree and branch, keeping the run and its history. */
  cleanup: async (id: string): Promise<void> => {
    return api.post<void>(`/loopruns/${id}/cleanup`, {});
  },

  /**
   * The container and folder VS Code attaches to for the run's worktree, starting a stopped container again.
   * Refused with 409 where runs do not execute in Docker or Podman containers.
   */
  openInEditor: async (id: string): Promise<{ containerName: string; folder: string }> => {
    return api.post<{ containerName: string; folder: string }>(`/loopruns/${id}/editor`, {});
  },

  /** The agents that can be opened in a terminal of the run, or the reason no terminal opens on it. */
  getAgentTerminalOptions: async (id: string): Promise<AgentTerminalOptions> => {
    return api.get<AgentTerminalOptions>(`/loopruns/${id}/agent-terminal/options`);
  },

  /** What the run's container uses of its CPU, memory, network and disk right now. */
  getContainerStats: async (id: string): Promise<ContainerStats> => {
    return api.get<ContainerStats>(`/loopruns/${id}/container-stats`);
  },

  pause: async (id: string): Promise<void> => {
    return api.post<void>(`/loopruns/${id}/pause`, {});
  },

  resume: async (id: string): Promise<void> => {
    return api.post<void>(`/loopruns/${id}/resume`, {});
  },

  halt: async (id: string): Promise<void> => {
    return api.post<void>(`/loopruns/${id}/halt`, {});
  },

  resumeSteer: async (id: string, note?: string): Promise<void> => {
    return api.post<void>(`/loopruns/${id}/resume-steer`, { note: note ?? null });
  },

  /** Retry the node a run is parked on after it failed: it starts over from scratch, with the optional note after its prompt. */
  retryFailedNode: async (id: string, note?: string): Promise<void> => {
    return api.post<void>(`/loopruns/${id}/failed-node/retry`, { note: note ?? null });
  },

  /** Resume the node a run is parked on after it failed, in the same agent session and the run's files as they were left. */
  resumeFailedNode: async (id: string, note?: string): Promise<void> => {
    return api.post<void>(`/loopruns/${id}/failed-node/resume`, { note: note ?? null });
  },

  /**
   * Drops one of the pull-request writes the round intends to make, before the
   * PR node makes it. The thread stays open and the finding stays undelivered,
   * so a later review raises it again rather than it vanishing.
   */
  dropQueuedPrWrite: async (id: string, writeId: string): Promise<void> => {
    return api.delete<void>(`/loopruns/${id}/pr-queue/${encodeURIComponent(writeId)}`);
  },

  retryFromNode: async (id: string, runNodeId: string): Promise<void> => {
    return api.post<void>(`/loopruns/${id}/nodes/${runNodeId}/retry`, {});
  },

  resumeFromNode: async (id: string, runNodeId: string): Promise<void> => {
    return api.post<void>(`/loopruns/${id}/nodes/${runNodeId}/resume`, {});
  },

  setRetain: async (id: string, retain: boolean): Promise<{ id: string; retain: boolean }> => {
    return api.put<{ id: string; retain: boolean }>(`/loopruns/${id}/retain`, { retain });
  },

  getEvents: async (runId: string, cursor = 0, limit = 100): Promise<EventLogPage> => {
    return api.get<EventLogPage>(`/loopruns/${runId}/events?cursor=${cursor}&limit=${limit}`);
  },

  /** The run's check executions, and its checks' warnings at the worktree's current tree. */
  getChecks: async (runId: string): Promise<RunChecksView> => {
    return api.get<RunChecksView>(`/loopruns/${runId}/checks`);
  },

  /** A page of one check execution's log, readable while it runs: its last lines, or from `offset` on. */
  getCheckLog: async (
    runId: string,
    executionId: string,
    page?: { offset: number; limit: number },
  ): Promise<RunCheckLogPage> => {
    const query = page ? `?offset=${page.offset}&limit=${page.limit}` : "";
    return api.get<RunCheckLogPage>(`/loopruns/${runId}/checks/${executionId}/log${query}`);
  },

  /** The run's conversation, or with `after` only what follows that event. */
  getConversation: async (runId: string, after?: number): Promise<RunConversation> => {
    const query = after ? `?after=${after}` : "";
    return api.get<RunConversation>(`/loopruns/${runId}/conversation${query}`);
  },

  getSessionPreview: async (
    runId: string,
    adapterName: string,
    sessionId: string,
    beforeOffset?: number,
  ): Promise<LoopRunSessionPreview> => {
    const params = new URLSearchParams({
      adapterName,
      sessionId,
      tail: String(SESSION_PREVIEW_PAGE),
    });
    if (beforeOffset !== undefined) params.set("beforeOffset", String(beforeOffset));
    return api.get<LoopRunSessionPreview>(`/loopruns/${runId}/sessions/preview?${params}`);
  },
};

export const repositoryService = {
  getAll: async (opts?: { skip?: number; take?: number }): Promise<Repository[]> => {
    return api.get<Repository[]>(`/repositories${pageQuery(opts)}`);
  },

  /** Every repository, read page by page past the server's per-request cap. */
  getEvery: async (): Promise<Repository[]> =>
    readEveryPage((opts) => repositoryService.getAll(opts)),

  getById: async (id: string): Promise<Repository> => {
    return api.get<Repository>(`/repositories/${id}`);
  },

  create: async (data: RepositoryInput): Promise<Repository> => {
    return api.post<Repository>("/repositories", data);
  },

  update: async (id: string, data: RepositoryInput): Promise<Repository> => {
    return api.put<Repository>(`/repositories/${id}`, data);
  },

  // The custom .env is masked out of every other repository payload; this is the
  // one endpoint that hands back the plaintext, so the signed-in user can edit
  // what is stored rather than retyping it. It is refused to coding agents, and
  // fetching it at all is worth doing only when an editor is actually open.
  getPreviewEnv: async (id: string): Promise<string> => {
    const body = await api.get<{ previewEnv: string | null }>(`/repositories/${id}/preview-env`);
    return body.previewEnv ?? "";
  },

  // Removing the .env needs its own call: the update endpoint reads an empty
  // previewEnv as "keep the stored value".
  clearPreviewEnv: async (id: string): Promise<Repository> => {
    return api.delete<Repository>(`/repositories/${id}/preview-env`);
  },

  test: async (id: string): Promise<ConnectionTestResult> => {
    return api.post<ConnectionTestResult>(`/repositories/${id}/test`, {});
  },

  delete: async (id: string): Promise<void> => {
    return api.delete<void>(`/repositories/${id}`);
  },

  inspectRemote: async (
    cloneUrl: string,
    remoteProviderId?: string,
  ): Promise<{ name: string | null; defaultBranch: string | null }> => {
    return api.post<{ name: string | null; defaultBranch: string | null }>(
      "/repositories/inspect-remote",
      { cloneUrl, remoteProviderId },
    );
  },
};

export const storeToolService = {
  list: async (): Promise<StoreToolList> => {
    return api.get<StoreToolList>("/store-tools");
  },

  create: async (data: StoreToolDefinition): Promise<StoreTool> => {
    return api.post<StoreTool>("/store-tools", data);
  },

  update: async (id: string, data: StoreToolDefinition): Promise<StoreTool> => {
    return api.put<StoreTool>(`/store-tools/${id}`, data);
  },

  /** Retries a failed install, or looks for a newer version now. */
  install: async (id: string): Promise<void> => {
    return api.post<void>(`/store-tools/${id}/install`, {});
  },

  remove: async (id: string): Promise<void> => {
    return api.delete<void>(`/store-tools/${id}`);
  },

  /** Starts removing what was not used for two days; `list` says how it goes. */
  cleanUp: async (): Promise<void> => {
    return api.post<void>("/store-tools/clean-up", {});
  },
};

export const packageFeedService = {
  list: async (): Promise<PackageFeed[]> => {
    return api.get<PackageFeed[]>("/package-feeds");
  },

  create: async (data: { name: string; feedUrl: string; pat: string }): Promise<PackageFeed> => {
    return api.post<PackageFeed>("/package-feeds", data);
  },

  /** An empty `pat` keeps the stored one; the name cannot change. */
  update: async (id: string, data: { feedUrl: string; pat: string }): Promise<PackageFeed> => {
    return api.put<PackageFeed>(`/package-feeds/${id}`, data);
  },

  remove: async (id: string): Promise<void> => {
    return api.delete<void>(`/package-feeds/${id}`);
  },

  test: async (id: string): Promise<ConnectionTestResult> => {
    return api.post<ConnectionTestResult>(`/package-feeds/${id}/test`, {});
  },
};

export const globalVariableService = {
  getAll: async (): Promise<GlobalVariable[]> => {
    return api.get<GlobalVariable[]>("/global-variables");
  },

  create: async (data: { name: string; value: string }): Promise<GlobalVariable> => {
    return api.post<GlobalVariable>("/global-variables", data);
  },

  /** The name cannot change. */
  update: async (id: string, value: string): Promise<GlobalVariable> => {
    return api.put<GlobalVariable>(`/global-variables/${id}`, { value });
  },

  delete: async (id: string): Promise<void> => {
    return api.delete<void>(`/global-variables/${id}`);
  },
};

export const loopTemplateProposalService = {
  /** Newest first. */
  list: async (filter: {
    status?: LoopTemplateProposalStatus;
    templateId?: string;
    workItemId?: string;
    chatSessionId?: string;
  }): Promise<LoopTemplateProposal[]> => {
    const scoped = filter.workItemId || filter.chatSessionId;
    const requests = await requestService.list({
      kind: "loopTemplate",
      workItemId: filter.workItemId,
      chatSessionId: filter.chatSessionId,
      state: filter.status ? requestStateOf(filter.status) : scoped ? undefined : "pending",
    });
    return requests
      .map(loopTemplateFromRequest)
      .filter((proposal) => !filter.templateId || proposal.templateId === filter.templateId);
  },

  /** With the whole proposed document. */
  get: async (requestId: string): Promise<LoopTemplateProposal> =>
    loopTemplateFromRequest(await requestService.get(requestId)),

  /** Pending requests per template id; a template with none is absent. */
  pendingCounts: async (): Promise<Record<string, number>> => {
    const counts: Record<string, number> = {};
    for (const proposal of await loopTemplateProposalService.list({ status: "Pending" }))
      counts[proposal.templateId] = (counts[proposal.templateId] ?? 0) + 1;
    return counts;
  },

  reject: async (requestId: string, reason?: string): Promise<AiRequest> =>
    requestService.reject(requestId, reason),
};

export const remoteProviderService = {
  getAll: async (opts?: { skip?: number; take?: number }): Promise<RemoteProvider[]> => {
    return api.get<RemoteProvider[]>(`/remoteproviders${pageQuery(opts)}`);
  },

  getEvery: async (): Promise<RemoteProvider[]> =>
    readEveryPage((opts) => remoteProviderService.getAll(opts)),

  getAvailableTypes: async (): Promise<RemoteProviderTypeOption[]> => {
    return api.get<RemoteProviderTypeOption[]>("/remoteproviders/types");
  },

  getById: async (id: string): Promise<RemoteProvider> => {
    return api.get<RemoteProvider>(`/remoteproviders/${id}`);
  },

  create: async (data: Partial<RemoteProvider>): Promise<RemoteProvider> => {
    return api.post<RemoteProvider>("/remoteproviders", data);
  },

  update: async (id: string, data: Partial<RemoteProvider>): Promise<RemoteProvider> => {
    return api.put<RemoteProvider>(`/remoteproviders/${id}`, data);
  },

  delete: async (id: string): Promise<void> => {
    return api.delete<void>(`/remoteproviders/${id}`);
  },

  test: async (id: string): Promise<ConnectionTestResult> => {
    return api.post<ConnectionTestResult>(`/remoteproviders/${id}/test`, {});
  },
};

export const aiProviderService = {
  getAll: async (): Promise<AiProvider[]> =>
    readEveryPage((opts) => api.get<AiProvider[]>(`/aiproviders${pageQuery(opts)}`)),

  getById: async (id: string): Promise<AiProvider> => {
    return api.get<AiProvider>(`/aiproviders/${id}`);
  },

  create: async (data: NewAiProvider): Promise<AiProvider> => {
    return api.post<AiProvider>("/aiproviders", data);
  },

  update: async (id: string, data: Partial<AiProvider>): Promise<AiProvider> => {
    return api.put<AiProvider>(`/aiproviders/${id}`, data);
  },

  delete: async (id: string): Promise<void> => {
    return api.delete<void>(`/aiproviders/${id}`);
  },

  /** The entries of unsaved settings no launch would be given. */
  notUsed: async (data: {
    id?: string;
    name: string;
    type: string;
    baseUrl: string;
    settings: string;
  }): Promise<{ notUsed: string[] }> => {
    return api.post<{ notUsed: string[] }>("/aiproviders/not-used", data);
  },
};

export const aiAgentService = {
  /**
   * Every agent. Tag holders and the default agent can be anywhere in the
   * list, so callers resolving a tag need all of it, not the first page.
   */
  getAll: async (): Promise<AiAgent[]> =>
    readEveryPage((opts) => api.get<AiAgent[]>(`/aiagents${pageQuery(opts)}`)),

  create: async (data: AiAgentInput): Promise<AiAgent> => {
    return api.post<AiAgent>("/aiagents", data);
  },

  update: async (id: string, data: AiAgentInput): Promise<AiAgent> => {
    return api.put<AiAgent>(`/aiagents/${id}`, data);
  },

  setDefault: async (id: string): Promise<AiAgent> => {
    return api.post<AiAgent>(`/aiagents/${id}/set-default`, {});
  },

  preview: async (
    data: Pick<AiAgentInput, "aiProviderId" | AiAgentSettingName>,
  ): Promise<AiAgentPreview> => {
    return api.post<AiAgentPreview>("/aiagents/preview", data);
  },

  /** What will be different for the agent under another provider, as the server works it out. */
  previewMove: async (id: string, targetProviderId: string): Promise<{ changes: string[] }> => {
    return api.post<{ changes: string[] }>(`/aiagents/${id}/move/preview`, { targetProviderId });
  },

  /** Refused with 409 when the changes are no longer the ones the preview listed. */
  move: async (id: string, targetProviderId: string, changes: string[]): Promise<AiAgent> => {
    return api.post<AiAgent>(`/aiagents/${id}/move`, { targetProviderId, changes });
  },

  /** What refers to the agent, for the question whether to delete it. */
  getUsage: async (id: string): Promise<{ uses: string[]; notes: string[] }> => {
    return api.get<{ uses: string[]; notes: string[] }>(`/aiagents/${id}/usage`);
  },

  delete: async (id: string): Promise<void> => {
    return api.delete<void>(`/aiagents/${id}`);
  },
};

/** What a CLI is configured for: a provider, or an agent as overrides of its provider. */
export interface CliConfigureTarget {
  kind: "provider" | "agent";
  id: string;
}

export const cliConfigurePath = ({ kind, id }: CliConfigureTarget): string =>
  `/${kind === "agent" ? "aiagents" : "aiproviders"}/${id}/configure`;

export const cliConfigureService = {
  /** `pending` while the CLI is open or its files are still being read. */
  getReview: async (
    target: CliConfigureTarget,
  ): Promise<{ pending: boolean; review: CliReview | null }> =>
    api.get<{ pending: boolean; review: CliReview | null }>(`${cliConfigurePath(target)}/review`),

  /** Refused with 409 when a setting it would change was changed in ILD meanwhile. */
  save: async (target: CliConfigureTarget, reviewId: string): Promise<void> => {
    await api.post(`${cliConfigurePath(target)}/review/${reviewId}/save`, {});
  },

  discard: async (target: CliConfigureTarget, reviewId: string): Promise<void> => {
    await api.delete<void>(`${cliConfigurePath(target)}/review/${reviewId}`);
  },
};

/** A change to a chat's settings; an omitted part is left alone. */
export interface ChatSettingsChange {
  permissions?: Partial<ActorPermissions>;
  /** Chat-only (ADR-0052); not a permission, so a grant cannot be sent it. */
  overrideWorkItemPermissions?: boolean;
  repositories?: boolean;
  addWorkItemIds?: string[];
  removeWorkItemIds?: string[];
}

export const chatService = {
  /** The user's retained chats as lightweight history rows, newest first. */
  listHistory: async (): Promise<ChatSessionSummary[]> => {
    return api.get<ChatSessionSummary[]>("/chat/history");
  },

  /** Resume one chat: its full transcript and continued agent session. */
  getById: async (id: string): Promise<ChatSession> => {
    return api.get<ChatSession>(`/chat/${id}`);
  },

  start: async (
    aiProviderId: string,
    repositories: boolean,
    permissions?: ActorPermissions,
    selectedWorkItemIds?: string[],
    overrideWorkItemPermissions?: boolean,
  ): Promise<ChatSession> => {
    return api.post<ChatSession>("/chat", {
      aiProviderId,
      repositories,
      permissions,
      selectedWorkItemIds,
      overrideWorkItemPermissions,
    });
  },

  /** Give a chat whose agent was deleted another of the same provider type. */
  setAgent: async (id: string, aiAgentId: string): Promise<void> => {
    await api.put<void>(`/chat/${id}/agent`, { aiAgentId });
  },

  /**
   * Change the chat's repositories permission, permissions, scope or selected list;
   * an omitted part is left alone.
   * Only the operator can: the route is not open to an agent. A permission or list change holds at once,
   * a repositories change from the next turn.
   */
  updateSettings: async (id: string, change: ChatSettingsChange): Promise<void> => {
    await api.put<void>(`/chat/${id}/settings`, change);
  },

  /** Every work item the chat created, newest first. */
  createdWorkItems: async (id: string): Promise<ChatListedItem[]> => {
    return api.get<ChatListedItem[]>(`/chat/${id}/created-workitems`);
  },

  /** Make the chat follow a work item inside its scope; it is woken when its run parks, completes or fails, its status changes to anything but Running or Human Feedback, or it is deleted. */
  follow: async (id: string, workItemId: string): Promise<void> => {
    await api.post<void>(`/chat/${id}/follows`, { workItemId });
  },

  /** Stop the chat following a work item. */
  unfollow: async (id: string, workItemId: string): Promise<void> => {
    await api.delete<void>(`/chat/${id}/follows/${encodeURIComponent(workItemId)}`);
  },

  /**
   * Send a message, which interrupts whatever turn is running rather than queueing.
   * Resolves with the id of the turn the server started, so the caller knows which
   * turn is in flight without waiting for the start broadcast. Null only if the
   * answer carried no id — nothing the API does, but a body a proxy stripped should
   * leave the send working, settled by the read that follows it.
   */
  sendMessage: async (
    sessionId: string,
    content: string,
    openWorkItemId?: string | null,
    openLoopDocument?: string | null,
    openSettingsSection?: string | null,
  ): Promise<string | null> => {
    const accepted = await api.post<ChatSendAccepted | null>(`/chat/${sessionId}/messages`, {
      content,
      openWorkItemId: openWorkItemId ?? null,
      openLoopDocument: openLoopDocument ?? null,
      openSettingsSection: openSettingsSection ?? null,
    });
    return accepted?.turnId ?? null;
  },

  /**
   * Cancel the chat's in-flight turn. The partial reply is still persisted and
   * announced over the hub, so the caller waits for that turn's
   * `ChatTurnCompleted` rather than settling its own view. A no-op when the turn
   * already finished — which is why a caller that cares re-reads the chat once
   * the request comes back rather than assuming the turn is over.
   */
  interrupt: async (sessionId: string): Promise<void> => {
    await api.post<void>(`/chat/${sessionId}/interrupt`, {});
  },

  /** Record that the chat has been read up to `sequence`. The server never lowers it. */
  markRead: async (id: string, sequence: number): Promise<void> => {
    await api.post<void>(`/chat/${id}/read`, { sequence });
  },

  /** Give one of the user's chats the title they chose; it is never retitled automatically after. */
  rename: async (id: string, name: string): Promise<void> => {
    await api.put<void>(`/chat/${id}/name`, { name });
  },

  /** Star or unstar one of the user's chats; its last activity is left alone. */
  setFavorite: async (id: string, favorite: boolean): Promise<void> => {
    await api.put<void>(`/chat/${id}/favorite`, { favorite });
  },

  /** The ids of the user's chats with a message containing `query`, case-insensitively. */
  searchChats: async (query: string): Promise<string[]> => {
    return api.get<string[]>(`/chat/search?q=${encodeURIComponent(query)}`);
  },

  /** Hard-delete one retained chat. */
  deleteOne: async (id: string): Promise<void> => {
    await api.delete<void>(`/chat/${id}`);
  },

  /** Hard-delete the given chats in one request; ids the user does not own are ignored. */
  deleteMany: async (ids: string[]): Promise<void> => {
    await api.post<void>("/chat/delete", { ids });
  },
};

/** The signed-in user's chat schedules: each starts a chat turn of theirs on a cron. */
export const chatScheduleService = {
  /** The schedules, and whether the global scheduler pause holds them. */
  list: async (): Promise<ChatScheduleList> => {
    return api.get<ChatScheduleList>("/chat/schedules");
  },

  create: async (input: ChatScheduleInput): Promise<ChatSchedule> => {
    return api.post<ChatSchedule>("/chat/schedules", input);
  },

  update: async (id: string, input: ChatScheduleInput): Promise<ChatSchedule> => {
    return api.put<ChatSchedule>(`/chat/schedules/${id}`, input);
  },

  delete: async (id: string): Promise<void> => {
    await api.delete<void>(`/chat/schedules/${id}`);
  },

  /** Fires it once now, paused or disabled. Resolves with the firing, which may be a skip. */
  runNow: async (id: string): Promise<ChatScheduleFiring> => {
    return api.post<ChatScheduleFiring>(`/chat/schedules/${id}/run`, {});
  },
};

export const analyticsService = {
  getOverview: async (filters?: AnalyticsFilters): Promise<RunAnalyticsOverview> => {
    const params = new URLSearchParams();
    if (filters?.from) params.set("from", filters.from);
    if (filters?.to) params.set("to", filters.to);
    if (filters?.provider) params.set("provider", filters.provider);
    if (filters?.granularity) params.set("granularity", filters.granularity);
    const qs = params.toString();
    return api.get<RunAnalyticsOverview>(`/analytics${qs ? `?${qs}` : ""}`);
  },

  /** Clears all stored analytics, or only what is older than the given number of days. */
  clear: async (olderThanDays?: number): Promise<void> => {
    await api.delete<void>(
      `/analytics${olderThanDays === undefined ? "" : `?olderThanDays=${olderThanDays}`}`,
    );
  },
};

/**
 * The live level is a Serilog switch nobody persists: it is readable and
 * writable while the process runs, and returns to `startupLevel` on restart.
 */
export interface LogLevelStatus {
  level: string;
  startupLevel: string;
  isOverride: boolean;
}

export const loggingService = {
  getLevel: async (): Promise<LogLevelStatus> => {
    return api.get<LogLevelStatus>("/logging/level");
  },
  setLevel: async (level: string): Promise<LogLevelStatus> => {
    return api.put<LogLevelStatus>("/logging/level", { level });
  },
  /** The most recent lines the backend still holds, newest first. */
  getEntries: async (options?: {
    take?: number;
    minimumLevel?: string;
    search?: string;
  }): Promise<LogEntry[]> => {
    const params = new URLSearchParams();
    params.set("take", String(options?.take ?? 200));
    if (options?.minimumLevel) params.set("minimumLevel", options.minimumLevel);
    if (options?.search) params.set("search", options.search);
    return api.get<LogEntry[]>(`/logging/entries?${params}`);
  },
};

export const agentAdapterService = {
  /** Every registered provider type with the model capability its adapter declares. */
  getAdapters: async (): Promise<AgentAdapterDescriptor[]> => {
    return api.get<AgentAdapterDescriptor[]>("/AgentAdapters");
  },
  getConfigSchema: async (providerType: string): Promise<ConfigFieldDescriptor[]> => {
    return api.get<ConfigFieldDescriptor[]>(`/AgentAdapters/${providerType}/config-schema`);
  },
};

export const managedAgentService = {
  getAll: async (): Promise<ManagedAgentStatus[]> => {
    return api.get<ManagedAgentStatus[]>("/managedagents");
  },
  update: async (key: string): Promise<ManagedAgentStatus> => {
    return api.post<ManagedAgentStatus>(`/managedagents/${key}/update`, {});
  },
  /** `previousVersion` is the version the user was shown; the server refuses if it has changed. */
  rollback: async (key: string, previousVersion: string): Promise<ManagedAgentStatus> => {
    return api.post<ManagedAgentStatus>(`/managedagents/${key}/rollback`, { previousVersion });
  },
};

export const SchedulerSettingKeys = {
  MaxConcurrent: "scheduler.maxConcurrent",
  IsPaused: "scheduler.isPaused",
  RunRetentionDays: "run.retentionDays",
  PrHeartbeatSeconds: "pr.heartbeatSeconds",
  MaxAiTraversals: "ai.maxTraversals",
  /** Retry a run parked by a provider interruption without waiting for a person. */
  ThrottleAutoResume: "throttle.autoResume",
  /** Minutes between those automatic retries, and how many a run may spend. */
  ThrottleRetryDelayMinutes: "throttle.retryDelayMinutes",
  ThrottleMaxRetries: "throttle.maxRetries",
} as const;

/** Read with all settings and never written: why this ILD takes no new work from its WorkItem Server. */
export const SCHEDULER_PROBLEM = "scheduler.problem";

/** Smart chat session titles, and the agent tag they run on (resolved like an AI node's). */
export const ChatTitleSettingKeys = {
  SmartTitles: "chat.smartTitles",
  TitleProviderTag: "chat.titleProviderTag",
  /** How many of a chat's messages may each be followed by a title attempt while it is untitled. */
  TitleMaxAttempts: "chat.titleMaxAttempts",
} as const;

export const ChatRetentionSettingKeys = {
  /** Whether unstarred chats with no new message for the days below are deleted. */
  AutoDeleteInactive: "chat.autoDeleteInactive",
  AutoDeleteInactiveDays: "chat.autoDeleteInactiveDays",
} as const;

/** The settings of Settings → Tools; each answers the value in effect until one is saved. */
export const ToolSettingKeys = {
  ToolsAutoUpdate: "tools.autoUpdate",
  ToolsWaitDays: "tools.waitDays",
  AgentsAutoUpdate: "tools.agentsAutoUpdate",
  AgentsWaitDays: "tools.agentsWaitDays",
  LanguagesWaitDays: "tools.languagesWaitDays",
  /** `0` removes nothing by itself. */
  UnusedDays: "tools.unusedDays",
} as const;

/** How long a sign-in survives. `0` disables that limit. */
export const SessionSettingKeys = {
  IdleDays: "session.idleDays",
  MaxDays: "session.maxDays",
} as const;

/** The most characters a global variable's value may have. */
export const GlobalVariableSettingKeys = {
  MaxLength: "globalVariables.maxLength",
} as const;

/** The operator's texts about single tasks, each added where an agent does its task. */
export const AgentInstructionSettingKeys = {
  CreateWorkItem: "agentInstructions.createWorkItem",
  UpdateWorkItem: "agentInstructions.updateWorkItem",
  Comment: "agentInstructions.comment",
  ChatTitle: "agentInstructions.chatTitle",
} as const;

/**
 * The signed-in user's own UI preferences, kept on the server so they follow the
 * user to every device: one text value per key, which the UI defines.
 */
export const preferencesService = {
  getAll: async (): Promise<Record<string, string>> => {
    return api.get<Record<string, string>>("/preferences");
  },
  put: async (key: string, value: string): Promise<void> => {
    await api.put(`/preferences/${encodeURIComponent(key)}`, { value });
  },
};

/** What the first-run "Set up ILD" checklist reads: which of the setup steps the instance has done. */
export interface SetupStatus {
  /** A code host (remote provider) is connected, whether or not it has a repository yet. */
  hasCodeHost: boolean;
  hasRepository: boolean;
  hasAiProvider: boolean;
  hasLoopTemplate: boolean;
  hasWorkItem: boolean;
  /** A repository, an AI provider and a loop all exist, so a work item can run. */
  canRun: boolean;
  showChecklist: boolean;
}

export const setupService = {
  get: async (): Promise<SetupStatus> => api.get<SetupStatus>("/setup"),
  /** Hides the checklist for good, on every browser. */
  dismiss: async (): Promise<void> => {
    await api.post<void>("/setup/dismiss", {});
  },
  /** Creates each bundled example loop (Develop, Prototype, Ask, Review) that is not there yet. */
  importExampleLoops: async (): Promise<string[]> =>
    (await api.post<{ imported: string[] }>("/setup/example-loops", {})).imported,
};

export const settingsService = {
  getAll: async (): Promise<AppSetting[]> => {
    return api.get<AppSetting[]>("/settings");
  },
  get: async (key: string): Promise<AppSetting> => {
    return api.get<AppSetting>(`/settings/${key}`);
  },
  put: async (key: string, value: string): Promise<AppSetting> => {
    return api.put<AppSetting>(`/settings/${key}`, { value });
  },
  getAttachmentLimits: async (): Promise<AttachmentLimits> => {
    return api.get<AttachmentLimits>("/settings/attachments");
  },
  getRunHost: async (): Promise<RunHostInfo> => {
    return api.get<RunHostInfo>("/settings/run-host");
  },
  getCommitIdentity: async (): Promise<CommitIdentitySetting> => {
    return api.get<CommitIdentitySetting>("/settings/commit-identity");
  },
  saveCommitIdentity: async (name: string, email: string): Promise<CommitIdentitySetting> => {
    return api.put<CommitIdentitySetting>("/settings/commit-identity", { name, email });
  },
};

/** The egress filter mode: `off` logs only, `whitelist` allows listed hosts, `blacklist` blocks them. */
export const NetworkSettingKeys = {
  Mode: "network.mode",
  LogRetentionDays: "network.logRetentionDays",
} as const;

export const networkService = {
  getStatus: async (): Promise<NetworkStatus> => {
    return api.get<NetworkStatus>("/network/status");
  },
  getEntries: async (): Promise<NetworkPolicyEntry[]> => {
    return api.get<NetworkPolicyEntry[]>("/network/entries");
  },
  addEntry: async (data: {
    host: string;
    listKind: NetworkListKind;
    aiProviderId?: string | null;
    installers?: boolean;
  }): Promise<NetworkPolicyEntry> => {
    return api.post<NetworkPolicyEntry>("/network/entries", data);
  },
  updateEntry: async (
    id: string,
    data: {
      host: string;
      listKind: NetworkListKind;
      aiProviderId?: string | null;
      installers?: boolean;
    },
  ): Promise<NetworkPolicyEntry> => {
    return api.put<NetworkPolicyEntry>(`/network/entries/${id}`, data);
  },
  deleteEntry: async (id: string): Promise<void> => {
    return api.delete<void>(`/network/entries/${id}`);
  },
  getForwards: async (): Promise<NetworkForward[]> => {
    return api.get<NetworkForward[]>("/network/forwards");
  },
  addForward: async (data: {
    name: string;
    host: string;
    port: number;
    localPort: number;
  }): Promise<NetworkForward> => {
    return api.post<NetworkForward>("/network/forwards", data);
  },
  updateForward: async (
    id: string,
    data: { name: string; host: string; port: number; localPort: number },
  ): Promise<NetworkForward> => {
    return api.put<NetworkForward>(`/network/forwards/${id}`, data);
  },
  deleteForward: async (id: string): Promise<void> => {
    return api.delete<void>(`/network/forwards/${id}`);
  },
  getProtected: async (): Promise<NetworkProtectedDestination[]> => {
    return api.get<NetworkProtectedDestination[]>("/network/protected");
  },
  setProtected: async (id: string, enabled: boolean): Promise<NetworkProtectedDestination> => {
    return api.put<NetworkProtectedDestination>(`/network/protected/${id}`, { enabled });
  },
  /** A page of the log, newest first; `before` (the oldest row shown) pages back, the ids narrow it to one run, chat or work item. */
  getLog: async (
    options: {
      take?: number;
      before?: { timestamp: string; id: string };
      runId?: string;
      chatId?: string;
      workItemId?: string;
    } = {},
  ): Promise<NetworkLogPage> => {
    const query = new URLSearchParams({ take: String(options.take ?? 200) });
    if (options.before) {
      query.set("before", options.before.timestamp);
      query.set("beforeId", options.before.id);
    }
    if (options.runId) query.set("runId", options.runId);
    if (options.chatId) query.set("chatId", options.chatId);
    if (options.workItemId) query.set("workItemId", options.workItemId);
    return api.get<NetworkLogPage>(`/network/log?${query}`);
  },
  /** The distinct hosts logged for a scope (`global`, `installers` or `provider` with its id) over the last `days`. */
  getLogDestinations: async (
    scope: "global" | "installers" | "provider",
    providerId?: string,
    days = 7,
  ): Promise<NetworkLogDestination[]> => {
    const query = new URLSearchParams({ scope, days: String(days) });
    if (providerId) query.set("providerId", providerId);
    return api.get<NetworkLogDestination[]>(`/network/log/destinations?${query}`);
  },
  /** Allow each pattern in one scope at once; nothing is written when any of them is refused. */
  addAllowed: async (
    scope: "global" | "installers" | "provider",
    providerId: string | null,
    patterns: string[],
  ): Promise<NetworkPolicyEntry[]> => {
    const result = await api.post<{ created: NetworkPolicyEntry[] }>("/network/entries/bulk", {
      scope,
      aiProviderId: providerId,
      entries: patterns,
    });
    return result.created;
  },
  clearLog: async (): Promise<{ removed: number }> => {
    return api.delete<{ removed: number }>("/network/log");
  },
  /**
   * Promote a log line to a list; `scopeToProvider` limits the new entry to the line's provider and
   * `scopeToInstallers` to the installers' scope.
   */
  addLogEntryToList: async (
    id: string,
    listKind: NetworkListKind,
    scopeToProvider = false,
    scopeToInstallers = false,
  ): Promise<NetworkPolicyEntry> => {
    const target = listKind === "Whitelist" ? "whitelist" : "blacklist";
    return api.post<NetworkPolicyEntry>(`/network/log/${id}/${target}`, {
      scopeToProvider,
      scopeToInstallers,
    });
  },
};

export const workItemServerService = {
  get: async (): Promise<WorkItemServerConfig> => {
    return api.get<WorkItemServerConfig>("/workitemserver");
  },
  update: async (data: {
    url?: string | null;
    apiKey?: string | null;
    pollIntervalSeconds: number;
    graceIntervalSeconds: number;
  }): Promise<WorkItemServerConfig> => {
    return api.put<WorkItemServerConfig>("/workitemserver", data);
  },
};

export const storageService = {
  /** Measuring walks the disk, so a caller that loses interest should abort it. */
  getOverview: async (signal?: AbortSignal): Promise<StorageOverview> => {
    return api.get<StorageOverview>("/storage", signal);
  },
  getBackupStatus: async (signal?: AbortSignal): Promise<BackupStatus> => {
    return api.get<BackupStatus>("/storage/backups", signal);
  },
  /** The encrypted backup of one database, for the browser to save. */
  createBackup: async (database: BackupDatabaseKey, passphrase: string) => {
    return api.postForFile(`/storage/backups/${database}`, { passphrase });
  },
  restoreBackup: async (database: BackupDatabaseKey, form: FormData): Promise<RestoreResult> => {
    return api.postForm<RestoreResult>(`/storage/backups/${database}/restore`, form);
  },
  downloadPreRestoreBackup: async (database: BackupDatabaseKey): Promise<Blob> => {
    return api.getBlob(`/storage/backups/${database}/pre-restore`);
  },
  /** Deletes a repository's kept preview data: the storage page's Delete and the repository's Reset. Refused (409) while a preview of the repository is running. */
  deletePreviewData: async (repositoryId: string): Promise<void> => {
    await api.delete<void>(`/storage/preview-data/${repositoryId}`);
  },
};
