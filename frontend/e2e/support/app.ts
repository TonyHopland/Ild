import { expect, test as base, type Page, type Route, type WebSocketRoute } from "playwright/test";
import { FIXED_NODE_OUTPUTS } from "../../src/test-fixtures/parkedNode";
import {
  WorkItemStatus,
  type MissingDetails,
  type AiAgent,
  type AiProvider,
  type AttachmentLimits,
  type ChatScheduleList,
  type ChatSession,
  type ChatSessionSummary,
  type AgentTerminalOptions,
  type ContainerStats,
  type InstanceInfo,
  type LoopRun,
  type LoopTemplate,
  type NetworkLogEntry,
  type NetworkLogPage,
  type NetworkStatus,
  type RunHostInfo,
  type WorkItem,
  type WorkItemPermissions,
  type WorkItemServerConfig,
  type WorktreeCommits,
  type WorktreeFiles,
  type WorktreePreview,
} from "../../src/types";
import { makeAgent } from "../../src/test-fixtures/aiAgents";
import { missingDetails } from "../../src/test-fixtures/missingDetails";
import { aiAgent, aiProvider, loops, repository } from "./data";

type Connection = { hub: string; socket: WebSocketRoute; ping: ReturnType<typeof setInterval> };

type Answer = (request: { url: URL; body: any; params: string[] }) => unknown;

const SEPARATOR = "\u001e";
/** Well within the 30 s of silence after which the client reconnects, and reads its lists again. */
const PING_MS = 10_000;

const modelIn = (settings?: string): string => JSON.parse(settings || "{}").model ?? "";

/** An answer other than 200. */
export class Refusal {
  constructor(
    readonly status: number,
    readonly body: object,
  ) {}
}

/**
 * The server the app talks to, mocked in the browser: every `/api/v1` request is answered from
 * the state below, and the SignalR hubs connect to a socket the test can push events down. A test
 * sets the state it needs before it opens a page.
 */
export class FakeServer {
  items: WorkItem[] = [];
  runs: LoopRun[] = [];
  loops: LoopTemplate[] = loops();
  chats: (ChatSession & Pick<ChatSessionSummary, "hasUnread" | "isBusy" | "needsYou">)[] = [];
  /** The numbers of each loop's saved versions; each holds the graph the loop has now. */
  versions: number[] = [];
  tags: string[] = [];
  requests: object[] = [];
  networkLog: NetworkLogEntry[] = [];
  repositoryName: string = repository.name;
  defaultPermissions: WorkItemPermissions | undefined;
  missingDetails: MissingDetails = missingDetails();
  providers: AiProvider[] = [aiProvider];
  agents: AiAgent[] = [aiAgent];
  setupChecklist = false;
  /** What every parked run was asked with, and what its agent last said. */
  prompt: string | null = null;
  message: string | null = null;
  preview: WorktreePreview = {
    configured: false,
    state: "stopped",
    worktreePath: "/work/tree",
    configPath: null,
    profileName: null,
    publicHost: null,
    stateDirectory: null,
    message: null,
    services: [],
  };
  files: WorktreeFiles = { worktreePath: "/work/tree", files: [] };
  /** Requests nothing here answers; a test that makes one fails. */
  readonly unanswered: string[] = [];
  /** The body of every write, by `METHOD /path`. */
  readonly writes: { call: string; body: any }[] = [];
  private readonly answers: [string, RegExp, Answer][] = [];
  private readonly sockets = new Set<Connection>();
  private readonly invocations: string[] = [];

  constructor() {
    const item = (id: string) => this.items.find((i) => i.id === id);
    const run = (id: string) => this.runs.find((r) => r.id === id);
    const template = (id: string) => this.loops.find((t) => t.id === id);
    const inStatuses = (url: URL) => {
      const statuses: string[] = url.searchParams.getAll("status");
      return statuses.length ? this.items.filter((i) => statuses.includes(i.status)) : this.items;
    };
    const slice = <T>(all: T[], url: URL) => {
      const skip = Number(url.searchParams.get("skip") ?? 0);
      return all.slice(skip, skip + Number(url.searchParams.get("take") ?? all.length));
    };

    this.get("/health", () => ({ status: "Healthy", version: "e2e" }));
    this.get("/auth/me", () => ({ id: "operator", username: "operator", createdAt: "" }));
    this.get("/preferences", () => ({}));
    this.put("/preferences/*", () => null);
    this.get("/setup", () => ({ canRun: true, showChecklist: this.setupChecklist }));
    this.get("/settings", () => []);
    this.get(
      "/instance",
      () =>
        ({
          name: "Example ILD",
          nameFromEnvironment: false,
          url: null,
          sameName: [],
        }) satisfies InstanceInfo,
    );
    this.get(
      "/settings/attachments",
      () =>
        ({
          maxBytesPerFile: 10_000_000,
          maxFilesPerRequest: 10,
          maxTotalBytesPerWorkItem: 100_000_000,
        }) satisfies AttachmentLimits,
    );
    this.get("/settings/run-host", () => ({ kind: "container" }) satisfies RunHostInfo);
    this.get("/settings/*", ({ params: [key] }) => ({ key, value: "" }));
    this.get(
      "/network/status",
      () =>
        ({
          enforcement: "enforced",
          reason: "",
          contained: true,
          proxyEnabled: true,
          proxyPort: 3128,
          directRoutes: [],
        }) satisfies NetworkStatus,
    );
    this.get("/network/entries", () => []);
    this.get("/network/forwards", () => []);
    this.get("/network/protected", () => []);
    this.get(
      "/network/log",
      () => ({ entries: this.networkLog, hasMore: false }) satisfies NetworkLogPage,
    );

    this.get("/workitems", ({ url }) => slice(this.items, url));
    this.get("/workitems/page", ({ url }) => ({
      items: slice(inStatuses(url), url),
      total: inStatuses(url).length,
    }));
    this.get("/workitems/counts", () =>
      Object.fromEntries(
        Object.values(WorkItemStatus).map((status) => [
          status,
          this.items.filter((i) => i.status === status).length,
        ]),
      ),
    );
    this.get("/workitems/tags", () => this.tags);
    this.get("/workitems/*", ({ params: [id] }) => item(id));
    this.post("/workitems", ({ body }) => {
      const created = {
        ...body,
        id: "wi-new",
        status: WorkItemStatus.Backlog,
        dependencyIds: [],
        createdAt: new Date().toISOString(),
      } as WorkItem;
      this.items.push(created);
      return created;
    });
    this.put("/workitems/*", ({ params: [id], body }) => {
      const found = item(id);
      return found && Object.assign(found, body);
    });
    this.put("/workitems/*/permissions", ({ params: [id], body }) => {
      const found = item(id);
      return found && (found.permissions = body);
    });
    this.post("/workitems/*/transition", ({ params: [id], body }) => {
      const found = item(id);
      if (!found) return undefined;
      found.status = body.targetStatus;
      return null;
    });
    this.get("/workitems/*/runs", ({ params: [id] }) =>
      this.runs.filter((r) => r.workItemId === id),
    );
    this.get("/workitems/*/dependencies", () => []);
    this.get("/workitems/*/dependents", () => []);
    this.get("/workitems/*/turn-variables", () => []);
    this.get("/workitems/*/history", () => []);
    this.get("/workitems/*/preview", () => this.preview);
    this.get("/workitems/*/files", () => this.files);
    this.get(
      "/workitems/*/files/commits",
      () => ({ baseSha: null, commits: [] }) satisfies WorktreeCommits,
    );

    this.get("/loopruns/*", ({ params: [id] }) => run(id));
    this.get("/loopruns/*/events", ({ params: [runId] }) => ({
      entries: this.prompt
        ? [{ id: 1, runId, eventType: "NodeStarted", payload: this.prompt }]
        : [],
      nextCursor: 0,
      hasMore: false,
    }));
    this.get("/loopruns/*/conversation", ({ params: [runId] }) => ({
      runId,
      messages: this.message
        ? [{ id: 1, runId, runNodeId: null, role: "ai", name: "Planner", text: this.message }]
        : [],
      lastEventId: 0,
    }));
    this.get("/loopruns/*/checks", () => ({
      executions: [],
      requests: [],
      currentError: null,
      warnings: [],
      definitionWarnings: [],
    }));
    this.get("/loopruns/*/branch", () => ({ eligible: false }));
    this.get("/loopruns/*/container-stats", () => ({ state: "stopped" }) satisfies ContainerStats);

    this.get("/looptemplates", ({ url }) => slice(this.loops, url));
    this.get("/looptemplates/node-outputs", () => FIXED_NODE_OUTPUTS);
    this.get("/looptemplates/*", ({ params: [id] }) => template(id));
    this.get("/looptemplates/*/versions", ({ params: [id] }) =>
      this.versions.map((versionNumber) => ({
        id: `${id}-v${versionNumber}`,
        loopTemplateId: id,
        versionNumber,
        createdAt: "2026-01-01T00:00:00Z",
      })),
    );
    this.get("/looptemplates/*/versions/*", ({ params: [id] }) => {
      const found = template(id);
      return found && { nodes: found.nodes, edges: found.edges };
    });
    this.post("/looptemplates/validate", () => ({ valid: true, errors: [] }));
    this.post("/looptemplates", ({ body }) => {
      this.loops.push({ ...template("tmpl-2")!, ...body, id: "tmpl-new", version: 1 });
      return { id: "tmpl-new" };
    });

    this.put("/looptemplates/*", ({ params: [id], body }) => {
      const found = template(id);
      if (!found) return undefined;
      const { fromRequestId: _request, ...saved } = body;
      Object.assign(found, saved, { version: found.version + 1 });
      return null;
    });

    const repositoryNow = () => ({
      ...repository,
      name: this.repositoryName,
      defaultWorkItemPermissions: this.defaultPermissions,
    });
    this.get("/repositories", ({ url }) => slice([repositoryNow()], url));
    this.get("/repositories/*", repositoryNow);
    this.get("/repositories/address-fill", () => this.missingDetails);
    this.get("/remoteproviders", () => []);
    this.get("/remoteproviders/types", () => []);
    this.get("/aiproviders", ({ url }) => slice(this.providers, url));
    this.post("/aiproviders", ({ body }) => {
      const { agentName, ...own } = body;
      const id = `ai-${this.providers.length + 1}`;
      const created = {
        ...own,
        id,
        model: modelIn(own.settings),
        createdAt: new Date().toISOString(),
      } as AiProvider;
      this.providers.push(created);
      this.agents.push(this.agentOf(created, { id, name: agentName }));
      return created;
    });
    this.post("/aiproviders/not-used", () => ({ notUsed: [] }));
    this.get("/aiagents", ({ url }) => slice(this.agents, url));
    this.post("/aiagents", ({ body }) => {
      const provider = this.providers.find((p) => p.id === body.aiProviderId)!;
      const created = this.agentOf(provider, {
        ...body,
        id: `agent-${this.agents.length + 1}`,
        effectiveModel: modelIn(body.settings) || provider.model,
      });
      this.agents.push(created);
      return created;
    });
    this.post("/aiagents/preview", ({ body }) => ({
      model:
        modelIn(body.settings) || this.providers.find((p) => p.id === body.aiProviderId)!.model,
      settings: body.settings || null,
      extraArgs: body.extraArgs || null,
      problems: [],
    }));
    this.get("/AgentAdapters", () => [
      {
        type: "claude-code",
        modelSupport: "Optional",
        displayName: "Claude Code",
        cliAuth: null,
        canSignIn: true,
      },
    ]);
    this.get("/AgentAdapters/*/config-schema", () => [
      { name: "extraArgs", label: "Extra CLI arguments", type: "Textarea", required: false },
    ]);
    this.get("/managedagents", () => []);
    this.get("/requests", () => this.requests);
    this.post("/requests/*/approve", ({ params: [id] }) => ({ id, state: "approved" }));
    this.post("/requests/*/reject", ({ params: [id] }) => ({ id, state: "rejected" }));
    this.post("/workitems/*/human-feedback/input", () => null);
    this.post("/workitems/*/human-feedback/reject", () => null);
    this.get("/global-variables", () => []);
    this.get("/package-feeds", () => []);
    this.get("/analytics", () => ({
      totalRuns: 0,
      totalInputTokens: 0,
      totalOutputTokens: 0,
      totalCostUsd: 0,
      templates: [],
      chats: [],
      providers: [],
      series: [],
      availableProviders: [],
      granularity: "Day",
    }));
    this.get(
      "/workitemserver",
      () =>
        ({
          url: "http://workitems.example",
          hasApiKey: true,
          pollIntervalSeconds: 5,
          graceIntervalSeconds: 60,
        }) satisfies WorkItemServerConfig,
    );

    this.get("/chat/history", () =>
      this.chats.map(({ id, name, createdAt, hasUnread, isBusy, needsYou }) => ({
        id,
        name,
        createdAt,
        updatedAt: null,
        hasUnread,
        isBusy,
        needsYou,
      })),
    );
    this.get(
      "/chat/schedules",
      () => ({ schedules: [], schedulerPaused: false }) satisfies ChatScheduleList,
    );
    this.get("/chat/*", ({ params: [id] }) => this.chats.find((c) => c.id === id));
    this.post("/chat/*/read", () => null);
  }

  private agentOf(provider: AiProvider, declared: Partial<AiAgent>): AiAgent {
    return makeAgent({
      aiProviderId: provider.id,
      providerName: provider.name,
      providerType: provider.type,
      effectiveModel: provider.model,
      ...declared,
    });
  }

  /** Lets a chat be started: it becomes `chat`, and takes messages. */
  answerNewChat(chat: ChatSession): void {
    this.post("/chat", () => {
      this.chats.push({ ...chat, hasUnread: false, isBusy: false, needsYou: false });
      return chat;
    });
    this.post("/chat/*/messages", () => ({ turnId: "turn-1" }));
  }

  /** What Open agent offers on any run. */
  answerAgentTerminalOptions(options: AgentTerminalOptions): void {
    this.get("/loopruns/*/agent-terminal/options", () => options);
  }

  /** Answers `path`, where `*` stands for one segment; for a route only one test needs. */
  on(method: string, path: string, answer: Answer): void {
    const pattern = new RegExp(`^${path.split("*").join("([^/]+)")}$`);
    this.answers.push([method, pattern, answer]);
  }

  private get(path: string, answer: Answer) {
    this.on("GET", path, answer);
  }
  private post(path: string, answer: Answer) {
    this.on("POST", path, answer);
  }
  private put(path: string, answer: Answer) {
    this.on("PUT", path, answer);
  }

  /** Sends a hub event to every connection of `hub` ("work-item" or "chat"). */
  push(hub: string, target: string, payload: unknown): void {
    const message = JSON.stringify({ type: 1, target, arguments: [payload] }) + SEPARATOR;
    for (const s of this.sockets) if (s.hub === hub) s.socket.send(message);
  }

  /** Stops the pings of every connection still open. */
  dispose(): void {
    for (const s of this.sockets) this.drop(s);
  }

  private drop(connection: Connection): void {
    clearInterval(connection.ping);
    this.sockets.delete(connection);
  }

  /** Whether a client has called the hub method, such as joining a chat's group. */
  invoked(method: string): boolean {
    return this.invocations.includes(method);
  }

  async install(page: Page): Promise<void> {
    // A literal path such as /workitems/page must win over a pattern such as /workitems/*, and a
    // test's own answer over the one here for the same path.
    const literalFirst = () =>
      [...this.answers]
        .reverse()
        .sort((a, b) => a[1].source.split("([^/]+)").length - b[1].source.split("([^/]+)").length);

    await page.addInitScript(() => {
      localStorage.setItem("auth_token", "e2e-token");
      localStorage.setItem("auth_user", JSON.stringify({ id: "operator", username: "operator" }));
    });
    await page.route(
      (url) => url.pathname.startsWith("/api/"),
      async (route: Route) => {
        const request = route.request();
        const url = new URL(request.url());
        const path = url.pathname.replace("/api/v1", "");
        const method = request.method();
        const body = request.postData() ? request.postDataJSON() : undefined;
        if (method !== "GET") this.writes.push({ call: `${method} ${path}`, body });
        for (const [verb, pattern, answer] of literalFirst()) {
          const match = verb === method ? pattern.exec(path) : null;
          if (!match) continue;
          const result = answer({ url, body, params: match.slice(1).map(decodeURIComponent) });
          if (result === undefined) break;
          if (result instanceof Refusal)
            return route.fulfill({ status: result.status, json: result.body });
          return route.fulfill(result === null ? { status: 204 } : { json: result });
        }
        this.unanswered.push(`${method} ${path}${url.search}`);
        return route.fulfill({ status: 404, json: { error: "Not mocked" } });
      },
    );
    await page.route(
      (url) => url.pathname.endsWith("/negotiate"),
      (route) =>
        route.fulfill({
          json: {
            negotiateVersion: 1,
            connectionId: "e2e",
            connectionToken: "e2e",
            availableTransports: [{ transport: "WebSockets", transferFormats: ["Text"] }],
          },
        }),
    );
    await page.routeWebSocket(/\/hubs\//, (socket) => {
      const hub = new URL(socket.url()).pathname.split("/").pop()!;
      let connection: Connection | undefined;
      socket.onClose(() => {
        if (connection) this.drop(connection);
        // Handling the close stops Playwright passing it on by itself.
        void socket.close();
      });
      socket.onMessage((data) => {
        for (const frame of String(data).split(SEPARATOR).filter(Boolean)) {
          const message = JSON.parse(frame);
          if (message.protocol) {
            socket.send(`{}${SEPARATOR}`);
            const ping = setInterval(() => socket.send(`{"type":6}${SEPARATOR}`), PING_MS);
            connection = { hub, socket, ping };
            this.sockets.add(connection);
          } else if (message.type === 1) {
            this.invocations.push(message.target);
            if (message.invocationId)
              socket.send(
                JSON.stringify({ type: 3, invocationId: message.invocationId }) + SEPARATOR,
              );
          }
        }
      });
    });
  }
}

export const test = base.extend<{ server: FakeServer }>({
  server: [
    async ({ page }, use) => {
      const server = new FakeServer();
      const errors: string[] = [];
      page.on("pageerror", (error) => errors.push(error.message));
      // A render error stops at an error boundary, which only logs it.
      page.on("console", (message) => {
        if (message.text().startsWith("ErrorBoundary caught:")) errors.push(message.text());
      });
      await server.install(page);
      await use(server);
      server.dispose();
      expect(server.unanswered, "requests the mocked API does not answer").toEqual([]);
      expect(errors, "uncaught errors in the page").toEqual([]);
    },
    { auto: true },
  ],
});

export { expect };
