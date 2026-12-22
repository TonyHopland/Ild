import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { act, render, screen, waitFor, fireEvent, cleanup, within } from "@testing-library/react";
import { MemoryRouter, useLocation } from "react-router";
import { AuthContext } from "../../hooks/useAuth";
import { AdapterModelSupport, ConfigFieldType } from "../../types";
import AiProviders from "./index";
import { reply as respond, stubFetch, type Call } from "../../test-support";

// What each adapter declares about a model, mirroring the real backend:
// the BYO-endpoint types require one, the CLI-auth types treat it as optional,
// and anything else declares nothing.
const DECLARED_MODEL_SUPPORT: Record<string, AdapterModelSupport> = {
  opencode: "Required",
  pi: "Required",
  "claude-code": "Optional",
  copilot: "Optional",
  codex: "Optional",
  agy: "Optional",
};

// How each CLI-auth adapter's CLI signs in, mirroring the real backend's
// declared traits; the BYO-endpoint types declare none.
const DECLARED_CLI_AUTH: Record<string, { cliName: string; signInStep: string }> = {
  "claude-code": {
    cliName: "Claude Code",
    signInStep:
      "let it run `claude setup-token` and sign in (with an active Claude Code subscription): ILD keeps the long-lived token it prints",
  },
  copilot: {
    cliName: "GitHub Copilot",
    signInStep:
      "run the `/login` slash command to sign in (with an active GitHub Copilot subscription)",
  },
  codex: {
    cliName: "Codex",
    signInStep: "choose **Sign in with Device Code** and sign in with your ChatGPT account",
  },
  agy: {
    cliName: "Antigravity",
    signInStep:
      "sign in with your Google account (or leave it and save a Gemini API key on the provider)",
  },
};

const DECLARED_DISPLAY_NAME: Record<string, string> = {
  opencode: "OpenCode",
  pi: "Pi",
  "claude-code": "Claude Code",
  copilot: "Copilot",
  codex: "Codex",
  agy: "Antigravity",
};

/** The `GET /AgentAdapters` payload for a set of provider types. */
function adapterList(types: string[]) {
  return types.map((type) => ({
    type,
    modelSupport: DECLARED_MODEL_SUPPORT[type] ?? "Unsupported",
    displayName: DECLARED_DISPLAY_NAME[type] ?? type,
    cliAuth: DECLARED_CLI_AUTH[type] ?? null,
  }));
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe("the Installed agents menu", () => {
  const status = (over: Record<string, unknown> = {}) =>
    piAgent({
      installedVersion: "0.80.2",
      updateAvailable: false,
      previousVersion: null,
      heldVersion: null,
      autoInstallVersion: null,
      autoInstallAfter: null,
      ...over,
    });

  test("reads the agents when it opens and not before, and again on every opening", async () => {
    const { calls } = serveProviders({ agents: [status()] });
    renderProviders();
    await screen.findByRole("button", { name: "Installed agents" });
    expect(
      calls.filter((c) => c.method === "GET" && c.path.toLowerCase().endsWith("/managedagents")),
    ).toHaveLength(0);

    await openAgentsPopover();
    await screen.findByText("v0.80.2");
    expect(
      calls.filter((c) => c.method === "GET" && c.path.toLowerCase().endsWith("/managedagents")),
    ).toHaveLength(1);

    fireEvent.click(screen.getByRole("button", { name: "Installed agents" }));
    await openAgentsPopover();
    await waitFor(() =>
      expect(
        calls.filter((c) => c.method === "GET" && c.path.toLowerCase().endsWith("/managedagents")),
      ).toHaveLength(2),
    );
  });

  test("the button carries a chevron that says it opens a menu, and turns over while it is open", async () => {
    serveProviders({ agents: [piAgent()] });
    renderProviders();

    const button = await screen.findByRole("button", { name: "Installed agents" });
    const chevron = button.querySelector(".ap-agents-chevron");
    expect(chevron).not.toBeNull();
    expect(chevron?.classList.contains("is-open")).toBe(false);
    expect(chevron?.getAttribute("aria-hidden")).toBe("true");

    fireEvent.click(button);
    expect(button.querySelector(".ap-agents-chevron")?.classList.contains("is-open")).toBe(true);

    fireEvent.click(button);
    expect(button.querySelector(".ap-agents-chevron")?.classList.contains("is-open")).toBe(false);
  });

  test("the bell, its badge and the count in the title are gone", async () => {
    serveProviders({ agents: [piAgent()] });
    renderProviders();

    await screen.findByRole("button", { name: "Installed agents" });

    expect(screen.queryByRole("button", { name: /Coding agents/i })).toBeNull();
    expect(screen.queryByText("🔔")).toBeNull();
  });

  test("shows each status: up to date, cooldown pending, held and not installed", async () => {
    const future = new Date(Date.now() + 3 * 24 * 3600 * 1000).toISOString();
    const past = new Date(Date.now() - 3600 * 1000).toISOString();
    serveProviders({
      agents: [
        status(),
        status({
          key: "opencode",
          displayName: "OpenCode",
          autoInstallVersion: "1.2.0",
          autoInstallAfter: future,
        }),
        status({
          key: "codex",
          displayName: "Codex",
          autoInstallVersion: "1.3.0",
          autoInstallAfter: past,
        }),
        status({
          key: "claude-code",
          displayName: "Claude Code",
          installedVersion: "1.0.0",
          heldVersion: "1.1.0",
        }),
        status({
          key: "extra",
          displayName: "Extra",
          installedVersion: null,
          latestVersion: null,
          updateAvailable: false,
        }),
      ],
    });
    renderProviders();
    await openAgentsPopover();

    const row = (name: string) =>
      within(
        screen
          .getByText(name, { selector: ".ap-agent-name" })
          .closest(".ap-agent-row") as HTMLElement,
      );
    expect(row("Pi").getByText("Up to date")).toBeTruthy();
    expect(
      row("OpenCode").getByText(
        `1.2.0 will install automatically after ${new Date(future).toLocaleDateString()}`,
      ),
    ).toBeTruthy();
    expect(
      row("Codex").getByText("1.3.0 will install automatically at the next check"),
    ).toBeTruthy();
    expect(
      row("Claude Code").getByText(
        "Held at 1.0.0 after rollback; skipping 1.1.0 until a newer version",
      ),
    ).toBeTruthy();
    expect(row("Extra").getByText("Not installed")).toBeTruthy();
  });

  test("offers Update only when a newer version exists and Roll back only when there is a previous one", async () => {
    serveProviders({
      agents: [
        status({ updateAvailable: true, latestVersion: "0.90.0", previousVersion: "0.80.1" }),
        status({ key: "opencode", displayName: "OpenCode", updateAvailable: false }),
      ],
    });
    renderProviders();
    await openAgentsPopover();

    const row = (name: string) =>
      within(
        screen
          .getByText(name, { selector: ".ap-agent-name" })
          .closest(".ap-agent-row") as HTMLElement,
      );
    expect(row("Pi").getByRole("button", { name: "Update to 0.90.0" })).toBeTruthy();
    expect(row("Pi").getByRole("button", { name: "Roll back to 0.80.1" })).toBeTruthy();
    expect(row("OpenCode").queryByRole("button")).toBeNull();
  });

  test("Roll back asks first, does nothing when cancelled, and rolls back when confirmed", async () => {
    const { calls } = serveProviders({
      agents: [status({ previousVersion: "0.80.1" })],
      rollbackAgent: () =>
        respond(200, status({ installedVersion: "0.80.1", previousVersion: null })),
    });
    renderProviders();
    await openAgentsPopover();

    fireEvent.click(screen.getByRole("button", { name: "Roll back to 0.80.1" }));
    const dialog = await screen.findByRole("dialog", { name: "Roll back Pi?" });
    expect(dialog.textContent).toMatch(/even while the agent is in use/);
    fireEvent.click(within(dialog).getByRole("button", { name: "Cancel" }));
    expect(writesTo(calls, "POST", "/managedagents/pi/rollback")).toHaveLength(0);

    fireEvent.click(screen.getByRole("button", { name: "Roll back to 0.80.1" }));
    fireEvent.click(
      within(await screen.findByRole("dialog", { name: "Roll back Pi?" })).getByRole("button", {
        name: "Roll back",
      }),
    );

    await waitFor(() =>
      expect(writesTo(calls, "POST", "/managedagents/pi/rollback")).toHaveLength(1),
    );
    expect(writesTo(calls, "POST", "/managedagents/pi/rollback")[0].body).toEqual({
      previousVersion: "0.80.1",
    });
    await waitFor(() => expect(screen.queryByRole("button", { name: /Roll back to/ })).toBeNull());
  });

  test("a failed rollback shows its reason on the row and keeps the action", async () => {
    serveProviders({
      agents: [status({ previousVersion: "0.80.1" })],
      rollbackAgent: () => respond(409, { error: "Pi has no previous version to roll back to." }),
    });
    renderProviders();
    await openAgentsPopover();

    fireEvent.click(screen.getByRole("button", { name: "Roll back to 0.80.1" }));
    fireEvent.click(
      within(await screen.findByRole("dialog", { name: "Roll back Pi?" })).getByRole("button", {
        name: "Roll back",
      }),
    );

    await screen.findByText("Pi has no previous version to roll back to.");
    expect(
      (screen.getByRole("button", { name: "Roll back to 0.80.1" }) as HTMLButtonElement).disabled,
    ).toBe(false);
  });

  test("claims nothing about being up to date when the latest version could not be read", async () => {
    serveProviders({
      agents: [status({ latestVersion: null, error: "Could not reach the npm registry." })],
    });
    renderProviders();
    await openAgentsPopover();

    expect(screen.getByText("Could not reach the npm registry.")).toBeTruthy();
    expect(screen.queryByText("Up to date")).toBeNull();
  });

  test("a rollback the server refuses reloads the list, so a stale Roll back is not offered again", async () => {
    const served = serveProviders({
      agents: [status({ previousVersion: "0.80.1" })],
      rollbackAgent: () => {
        served.backend.agents = [status({ previousVersion: null })];
        return respond(409, {
          error: "Pi would now roll back to 0.80.0, not 0.80.1; reload and try again.",
        });
      },
    });
    renderProviders();
    await openAgentsPopover();

    fireEvent.click(screen.getByRole("button", { name: "Roll back to 0.80.1" }));
    fireEvent.click(
      within(await screen.findByRole("dialog", { name: "Roll back Pi?" })).getByRole("button", {
        name: "Roll back",
      }),
    );

    await screen.findByText(/reload and try again/);
    await waitFor(() => expect(screen.queryByRole("button", { name: /Roll back to/ })).toBeNull());
  });

  test("a read that began before an action finished refreshes the other agents but keeps the acted-on row", async () => {
    const pi = piAgent();
    const piDone = piAgent({ installedVersion: "0.80.2", updateAvailable: false });
    const opencode = {
      ...piAgent(),
      key: "opencode",
      displayName: "OpenCode",
      latestVersion: "0.80.2",
    };
    const opencodeDone = { ...opencode, installedVersion: "0.80.2", updateAvailable: false };
    let reads = 0;
    let finishSecondRead: (agents: unknown[]) => void = () => {};
    let finishUpdate: (status: unknown) => void = () => {};
    const fetchMock = vi.fn((url: string, init?: RequestInit) => {
      if (init?.method === "POST" && /managedagents\/pi\/update/.test(url))
        return new Promise((resolve) => {
          finishUpdate = (json) =>
            resolve({ ok: true, status: 200, text: () => Promise.resolve(JSON.stringify(json)) });
        });
      if (url.toLowerCase().endsWith("/managedagents")) {
        reads++;
        if (reads === 1) return jsonResponse([pi, opencode]);
        return new Promise((resolve) => {
          finishSecondRead = (json) =>
            resolve({ ok: true, status: 200, text: () => Promise.resolve(JSON.stringify(json)) });
        });
      }
      if (url.includes("AgentAdapters")) return jsonResponse(adapterList(["opencode", "pi"]));
      return jsonResponse([]);
    });
    renderPage(fetchMock as unknown as ReturnType<typeof vi.fn>);
    await openAgentsPopover();

    fireEvent.click(
      within(
        screen
          .getByText("Pi", { selector: ".ap-agent-name" })
          .closest(".ap-agent-row") as HTMLElement,
      ).getByRole("button"),
    );
    const menu = screen.getByRole("button", { name: "Installed agents" });
    fireEvent.click(menu);
    fireEvent.click(menu);
    await waitFor(() => expect(reads).toBe(2));

    await act(async () => finishUpdate(piDone));
    await act(async () => finishSecondRead([pi, opencodeDone]));

    const row = (name: string) =>
      within(
        screen
          .getByText(name, { selector: ".ap-agent-name" })
          .closest(".ap-agent-row") as HTMLElement,
      );
    expect(row("Pi").getByText("Up to date")).toBeTruthy();
    expect(row("OpenCode").getByText("Up to date")).toBeTruthy();
  });

  test("Update lifts a hold: the row comes back without it", async () => {
    serveProviders({
      agents: [
        status({
          installedVersion: "0.80.1",
          updateAvailable: true,
          latestVersion: "0.80.2",
          heldVersion: "0.80.2",
        }),
      ],
      updateAgent: () => respond(200, status({ installedVersion: "0.80.2" })),
    });
    renderProviders();
    await openAgentsPopover();
    expect(screen.getByText(/Held at 0.80.1 after rollback/)).toBeTruthy();

    fireEvent.click(screen.getByRole("button", { name: "Update to 0.80.2" }));

    await screen.findByText("Up to date");
    expect(screen.queryByText(/Held at/)).toBeNull();
  });
});

// The MCP-capable adapters (opencode, claude-code) advertise a single
// "Custom MCP servers (JSON)" textarea via /AgentAdapters/{type}/config-schema.
const customMcpSchema = [
  {
    name: "customMcpServersJson",
    type: ConfigFieldType.Textarea,
    label: "Custom MCP servers (JSON)",
    required: false,
    defaultValue: null,
    description: "Optional. A JSON object mapping a server name to its definition.",
    options: null,
  },
];

// A URL-routed fetch mock: unlike the ordered queue above, it resolves each
// request by inspecting the URL/method, so the extra per-type config-schema
// fetch this feature adds can't desync the response order. `requests` records
// every call for assertions on the save payload.
function routingFetch(options: {
  providers?: unknown[];
  types?: string[];
  adapters?: unknown[];
  schema?: unknown[];
  agents?: unknown[];
  onWrite?: (url: string, init: RequestInit) => unknown;
  writeStatus?: number;
  requests: Array<{ url: string; method: string; body: unknown }>;
}) {
  const {
    providers = [],
    types = [],
    adapters,
    schema = [],
    agents = [],
    onWrite,
    writeStatus = 200,
    requests,
  } = options;
  return vi.fn(async (url: string, init?: RequestInit) => {
    const method = (init?.method as string) ?? "GET";
    const body = init?.body ? JSON.parse(init.body as string) : undefined;
    requests.push({ url, method, body });
    const ok = (json: unknown, status = 200) => ({
      ok: status < 400,
      status,
      text: () => Promise.resolve(JSON.stringify(json)),
    });

    if (method === "GET" && url.includes("config-schema")) return ok(schema);
    if (method === "GET" && url.includes("AgentAdapters"))
      return ok(adapters ?? adapterList(types));
    if (method === "GET" && url.includes("managedagents")) return ok(agents);
    if (method === "GET" && url.includes("aiproviders")) return ok(providers);
    if (method === "POST" || method === "PUT") return ok(onWrite?.(url, init!) ?? {}, writeStatus);
    return ok(null);
  });
}

function renderRouted(fetchMock: ReturnType<typeof routingFetch>) {
  vi.stubGlobal("fetch", fetchMock);
  const authValue = {
    user: { id: "1", username: "test", createdAt: "" },
    token: "test-token",
    isAuthenticated: true,
    isLoading: false,
    login: vi.fn(),
    logout: vi.fn(),
  };
  render(
    <MemoryRouter>
      <AuthContext.Provider value={authValue}>
        <AiProviders />
      </AuthContext.Provider>
    </MemoryRouter>,
  );
}

function jsonResponse(json: unknown, status = 200) {
  return Promise.resolve({
    ok: status < 400,
    status,
    text: () => Promise.resolve(JSON.stringify(json)),
  });
}

interface Backend {
  providers: Record<string, unknown>[];
  types: string[];
  agents: Record<string, unknown>[];
  updateAgent: (key: string) => Response;
  rollbackAgent: (key: string) => Response;
}

/** A backend holding `providers` and `agents`, applying each create, update and set-default to them. */
function serveProviders(init: Partial<Backend> = {}) {
  const backend: Backend = {
    providers: [],
    types: ["opencode", "pi"],
    agents: [],
    updateAgent: () => respond(404),
    rollbackAgent: () => respond(404),
    ...init,
  };
  const calls = stubFetch(({ method, path, body }) => {
    const lower = path.toLowerCase();
    const provider = /\/aiproviders\/([^/]+)(\/set-default)?$/.exec(lower);
    const agent = /\/managedagents\/([^/]+)\/(update|rollback)$/.exec(lower);
    if (method === "GET" && lower.includes("config-schema")) return respond(200, []);
    if (method === "GET" && lower.endsWith("/agentadapters"))
      return respond(200, adapterList(backend.types));
    if (method === "GET" && lower.endsWith("/managedagents")) return respond(200, backend.agents);
    if (method === "GET" && lower.endsWith("/aiproviders")) return respond(200, backend.providers);
    if (method === "POST" && agent)
      return agent[2] === "rollback"
        ? backend.rollbackAgent(agent[1])
        : backend.updateAgent(agent[1]);
    if (method === "POST" && lower.endsWith("/aiproviders")) {
      const created = {
        id: "ai-new-1",
        isDefault: false,
        createdAt: "2025-03-01T00:00:00Z",
        ...body,
      };
      backend.providers = [...backend.providers, created];
      return respond(201, created);
    }
    if (method === "POST" && provider?.[2]) {
      backend.providers = backend.providers.map((p) => ({
        ...p,
        isDefault: p.id === path.split("/")[4],
      }));
      return respond(
        200,
        backend.providers.find((p) => p.isDefault),
      );
    }
    if (method === "PUT" && provider) {
      const id = path.split("/")[4];
      backend.providers = backend.providers.map((p) => (p.id === id ? { ...p, ...body } : p));
      return respond(
        200,
        backend.providers.find((p) => p.id === id),
      );
    }
    return respond(404);
  });
  return { backend, calls };
}

const writesTo = (calls: Call[], method: string, pathEnd: string) =>
  calls.filter((c) => c.method === method && c.path.endsWith(pathEnd));

const piAgent = (over: Record<string, unknown> = {}) => ({
  key: "pi",
  displayName: "Pi",
  npmPackage: "@earendil-works/pi-coding-agent",
  installedVersion: "0.80.1",
  latestVersion: "0.80.2",
  updateAvailable: true,
  error: null,
  ...over,
});

function renderPage(mockFetchFn: ReturnType<typeof vi.fn>) {
  vi.stubGlobal("fetch", mockFetchFn);
  renderProviders();
}

function LocationSearch() {
  return <output aria-label="query">{useLocation().search}</output>;
}

function renderProviders(path = "/settings/ai-providers") {
  const authValue = {
    user: { id: "1", username: "test", createdAt: "" },
    token: "test-token",
    isAuthenticated: true,
    isLoading: false,
    login: vi.fn(),
    logout: vi.fn(),
  };

  render(
    <MemoryRouter initialEntries={[path]}>
      <LocationSearch />
      <AuthContext.Provider value={authValue}>
        <AiProviders />
      </AuthContext.Provider>
    </MemoryRouter>,
  );
}

// The installed coding agents live behind a menu in the header; the agents are read, and
// their version details and actions rendered, only once it is opened.
async function openAgentsPopover() {
  const menu = await screen.findByRole("button", { name: "Installed agents" });
  fireEvent.click(menu);
  await waitFor(() => expect(screen.queryByText("Loading…")).toBeNull());
}

describe("AI Providers page", () => {
  test("?new=provider opens the new provider form, and closing it clears the query", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn(async () => respond(200, [])),
    );
    renderProviders("/settings/ai-providers?new=provider");

    expect(await screen.findByRole("heading", { name: "New Provider" })).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Cancel" }));

    expect(screen.queryByRole("heading", { name: "New Provider" })).toBeNull();
    expect(screen.getByLabelText("query").textContent).toBe("");
  });

  test("renders provider list with name, type, URL, and model", async () => {
    const providers = [
      {
        id: "ai-1",
        name: "Pi",
        type: "pi",
        baseUrl: "http://pi.local",
        apiKey: "sk-secret",
        model: "gpt-4",
        isDefault: true,
        createdAt: "2025-01-01T00:00:00Z",
      },
      {
        id: "ai-2",
        name: "OpenCode",
        type: "opencode",
        baseUrl: "http://opencode.local",
        apiKey: "sk-secret-2",
        model: "claude-3",
        isDefault: false,
        createdAt: "2025-02-01T00:00:00Z",
      },
    ];

    serveProviders({ providers });
    renderProviders();

    await waitFor(() => {
      expect(screen.getByText("AI Providers")).toBeTruthy();
    });

    expect(screen.getByText("gpt-4")).toBeTruthy();
    expect(screen.getByText("claude-3")).toBeTruthy();
    expect(screen.getByText("http://pi.local")).toBeTruthy();
  });

  test("API key is masked in the list view", async () => {
    const providers = [
      {
        id: "ai-1",
        name: "Pi",
        type: "pi",
        baseUrl: "http://pi.local",
        apiKey: "sk-super-secret-key",
        model: "gpt-4",
        isDefault: true,
        createdAt: "2025-01-01T00:00:00Z",
      },
    ];

    serveProviders({ providers });
    renderProviders();

    await waitFor(() => {
      expect(screen.getByText("AI Providers")).toBeTruthy();
    });

    expect(screen.queryByText("sk-super-secret-key")).toBeFalsy();
    expect(screen.getByText("••••••••")).toBeTruthy();
  });

  test("create form opens, fills fields, and calls API on submit", async () => {
    const { calls } = serveProviders();
    renderProviders();

    await waitFor(() => {
      expect(screen.getByText("AI Providers")).toBeTruthy();
    });

    // Open create form
    fireEvent.click(screen.getByText("+ New Provider"));
    await waitFor(() => {
      expect(screen.getByText("New Provider")).toBeTruthy();
    });

    // Fill in required fields
    fireEvent.change(screen.getByLabelText("Name"), {
      target: { value: "Pi Local" },
    });

    const typeSelect = screen.getByLabelText("Type");
    fireEvent.change(typeSelect, {
      target: { value: "pi" },
    });

    fireEvent.change(screen.getByLabelText("Base URL"), {
      target: { value: "https://generativelanguage.googleapis.com" },
    });

    fireEvent.change(screen.getByLabelText("Model"), {
      target: { value: "gemini-pro" },
    });

    fireEvent.click(screen.getByText("Create"));

    await waitFor(() => {
      expect(screen.queryByText("New Provider")).toBeFalsy();
    });

    const posts = writesTo(calls, "POST", "/aiproviders");
    expect(posts).toHaveLength(1);
    expect(posts[0].body).toMatchObject({
      name: "Pi Local",
      type: "pi",
      baseUrl: "https://generativelanguage.googleapis.com",
      model: "gemini-pro",
    });
  });

  test("selecting the copilot CLI-auth type hides the auth fields but keeps the model", async () => {
    serveProviders({ types: ["opencode", "pi", "claude-code", "copilot"] });
    renderProviders();

    await waitFor(() => {
      expect(screen.getByText("AI Providers")).toBeTruthy();
    });

    fireEvent.click(screen.getByText("+ New Provider"));
    await waitFor(() => {
      expect(screen.getByText("New Provider")).toBeTruthy();
    });

    // Base URL / Model / API Key are shown until a CLI-auth type is picked.
    expect(screen.getByLabelText("Base URL")).toBeTruthy();

    fireEvent.change(screen.getByLabelText("Type"), {
      target: { value: "copilot" },
    });

    // CLI-auth: the fields the CLI owns disappear and the login note takes
    // their place. The model is not one of them — copilot's adapter declares it
    // optional, so the field stays and says what blank means.
    expect(screen.queryByLabelText("Base URL")).toBeFalsy();
    expect(screen.queryByLabelText("API Key")).toBeFalsy();
    expect(screen.getByLabelText("Model (optional)")).toBeTruthy();
    expect(screen.getByText(/Leave blank to use the CLI/)).toBeTruthy();
    expect(screen.getByText("/login")).toBeTruthy();
    expect(screen.getByText("/login").tagName).toBe("CODE");
    // The note is Copilot-specific rather than the Claude Code wording.
    const note = screen.getByText(
      (_, element) =>
        element?.className === "ap-cli-note" &&
        (element.textContent ?? "").includes("GitHub Copilot"),
    );
    expect(note).toBeTruthy();
  });

  test("edit form pre-fills fields and calls update API on save", async () => {
    const providers = [
      {
        id: "ai-1",
        name: "Pi",
        type: "pi",
        baseUrl: "http://pi.local",
        apiKey: "old-key",
        model: "gpt-4",
        isDefault: true,
        createdAt: "2025-01-01T00:00:00Z",
      },
    ];

    const { calls } = serveProviders({ providers });
    renderProviders();

    await waitFor(() => {
      expect(screen.getByText("AI Providers")).toBeTruthy();
    });

    // Open edit form
    fireEvent.click(screen.getByText("Edit"));
    await waitFor(() => {
      expect(screen.getByText("Edit Provider")).toBeTruthy();
    });

    // Form should be pre-filled
    const nameInput = screen.getByLabelText("Name");
    expect((nameInput as HTMLInputElement).value).toBe("Pi");

    // Change name
    fireEvent.change(nameInput, {
      target: { value: "Pi Updated" },
    });

    fireEvent.click(screen.getByText("Update"));

    await waitFor(() => {
      expect(screen.queryByText("Edit Provider")).toBeFalsy();
    });

    const puts = writesTo(calls, "PUT", "/aiproviders/ai-1");
    expect(puts).toHaveLength(1);
    expect(puts[0].body).toMatchObject({
      name: "Pi Updated",
      type: "pi",
      baseUrl: "http://pi.local",
      model: "gpt-4",
    });
  });

  test("Set as default button only shows on non-default providers and calls API", async () => {
    const providers = [
      {
        id: "ai-1",
        name: "Pi",
        type: "pi",
        baseUrl: "http://pi.local",
        apiKey: "key",
        model: "gpt-4",
        isDefault: true,
        createdAt: "2025-01-01T00:00:00Z",
      },
      {
        id: "ai-2",
        name: "OpenCode",
        type: "opencode",
        baseUrl: "http://opencode.local",
        apiKey: "key",
        model: "claude-3",
        isDefault: false,
        createdAt: "2025-02-01T00:00:00Z",
      },
    ];

    const { calls } = serveProviders({ providers });
    renderProviders();

    await waitFor(() => {
      expect(screen.getByText("AI Providers")).toBeTruthy();
    });

    // Exactly one "Set as default" button (only on the non-default OpenCode card).
    const buttons = screen.getAllByText("Set as default");
    expect(buttons.length).toBe(1);

    fireEvent.click(buttons[0]);

    await waitFor(() =>
      expect(writesTo(calls, "POST", "/aiproviders/ai-2/set-default")).toHaveLength(1),
    );
    expect(writesTo(calls, "POST", "/aiproviders/ai-2/set-default")[0].body).toEqual({});
  });

  test("shows installed + latest version and an enabled Update button when behind", async () => {
    const agents = [
      {
        key: "pi",
        displayName: "Pi",
        npmPackage: "@earendil-works/pi-coding-agent",
        installedVersion: "0.80.1",
        latestVersion: "0.80.2",
        updateAvailable: true,
        error: null,
      },
    ];

    serveProviders({ agents });
    renderProviders();

    await openAgentsPopover();

    expect(screen.getByText("v0.80.1")).toBeTruthy();
    expect(screen.getByText("0.80.2 is available")).toBeTruthy();
    const updateBtn = screen.getByText("Update to 0.80.2") as HTMLButtonElement;
    expect(updateBtn.disabled).toBe(false);
  });

  test("shows an 'Up to date' indicator (no action) when the agent is current", async () => {
    const agents = [
      {
        key: "opencode",
        displayName: "OpenCode",
        npmPackage: "@opencode/cli",
        installedVersion: "2.5.1",
        latestVersion: "2.5.1",
        updateAvailable: false,
        error: null,
      },
    ];

    serveProviders({ agents });
    renderProviders();

    await openAgentsPopover();

    // A current agent shows a plain status indicator, not an actionable button.
    const upToDate = screen.getByText("Up to date");
    expect(upToDate.tagName).toBe("SPAN");
    expect(screen.queryByRole("button", { name: /^(Update to|Install \d|Roll back)/ })).toBeNull();
  });

  test("offers an enabled Install button when the agent is not installed", async () => {
    const agents = [
      {
        key: "pi",
        displayName: "Pi",
        npmPackage: "@earendil-works/pi-coding-agent",
        installedVersion: null,
        latestVersion: "0.80.2",
        updateAvailable: true,
        error: null,
      },
    ];

    serveProviders({ agents });
    renderProviders();

    await openAgentsPopover();

    expect(screen.getByText("Not installed")).toBeTruthy();
    const installBtn = screen.getByText("Install 0.80.2") as HTMLButtonElement;
    expect(installBtn.disabled).toBe(false);
  });

  test("clicking Install installs the agent and reflects the new version", async () => {
    const { calls } = serveProviders({
      agents: [piAgent({ installedVersion: null })],
      updateAgent: () =>
        respond(200, piAgent({ installedVersion: "0.80.2", updateAvailable: false })),
    });
    renderProviders();

    await openAgentsPopover();
    fireEvent.click(screen.getByText("Install 0.80.2"));

    await waitFor(() => {
      expect(screen.getByText("Up to date")).toBeTruthy();
    });
    expect(writesTo(calls, "POST", "/managedagents/pi/update")).toHaveLength(1);
    expect(writesTo(calls, "POST", "/managedagents/pi/update")[0].body).toEqual({});
  });

  test("Install button is disabled when not installed and latest is unknown", async () => {
    const agents = [
      {
        key: "pi",
        displayName: "Pi",
        npmPackage: "@earendil-works/pi-coding-agent",
        installedVersion: null,
        latestVersion: null,
        updateAvailable: false,
        error: "Could not reach the npm registry.",
      },
    ];

    serveProviders({ agents });
    renderProviders();

    await openAgentsPopover();

    const btn = screen.getByText("Unavailable") as HTMLButtonElement;
    expect(btn.disabled).toBe(true);
  });

  test("clicking Update calls the update API and reflects the new version", async () => {
    const { calls } = serveProviders({
      agents: [piAgent()],
      updateAgent: () =>
        respond(200, piAgent({ installedVersion: "0.80.2", updateAvailable: false })),
    });
    renderProviders();

    await openAgentsPopover();
    fireEvent.click(screen.getByText("Update to 0.80.2"));

    await waitFor(() => {
      expect(screen.getByText("Up to date")).toBeTruthy();
    });
    expect(writesTo(calls, "POST", "/managedagents/pi/update")).toHaveLength(1);
    expect(writesTo(calls, "POST", "/managedagents/pi/update")[0].body).toEqual({});
  });

  test("shows an error when the update fails and leaves the button actionable", async () => {
    serveProviders({
      agents: [piAgent()],
      updateAgent: () => respond(502, { error: "npm install failed" }),
    });
    renderProviders();

    await openAgentsPopover();
    fireEvent.click(screen.getByText("Update to 0.80.2"));

    await waitFor(() => {
      expect(screen.getByText("npm install failed")).toBeTruthy();
    });

    // The previous version is intact; the button is still offering the same update.
    expect(screen.getByText("Update to 0.80.2")).toBeTruthy();
  });

  test("shows default badge for default provider", async () => {
    const providers = [
      {
        id: "ai-1",
        name: "Pi",
        type: "pi",
        baseUrl: "http://pi.local",
        apiKey: "key",
        model: "gpt-4",
        isDefault: true,
        createdAt: "2025-01-01T00:00:00Z",
      },
      {
        id: "ai-2",
        name: "OpenCode",
        type: "opencode",
        baseUrl: "http://opencode.local",
        apiKey: "key",
        model: "claude-3",
        isDefault: false,
        createdAt: "2025-02-01T00:00:00Z",
      },
    ];

    serveProviders({ providers });
    renderProviders();

    await waitFor(() => {
      expect(screen.getByText("AI Providers")).toBeTruthy();
    });

    expect(screen.getByText("Default")).toBeTruthy();
  });

  test("edit modal renders the Custom MCP servers field for an opencode provider and seeds its value", async () => {
    const providers = [
      {
        id: "ai-1",
        name: "OpenCode",
        type: "opencode",
        baseUrl: "http://opencode.local",
        apiKey: "key",
        model: "claude-3",
        isDefault: false,
        customMcpServersJson: '{"chrome-devtools":{"command":["npx"]}}',
        createdAt: "2025-02-01T00:00:00Z",
      },
    ];

    const requests: Array<{ url: string; method: string; body: unknown }> = [];
    renderRouted(
      routingFetch({ providers, types: ["opencode", "pi"], schema: customMcpSchema, requests }),
    );

    await waitFor(() => expect(screen.getByText("AI Providers")).toBeTruthy());

    fireEvent.click(screen.getByText("Edit"));

    // The schema-driven field appears and is pre-filled from the provider's
    // non-secret customMcpServersJson value.
    const textarea = (await screen.findByLabelText(
      "Custom MCP servers (JSON)",
    )) as HTMLTextAreaElement;
    expect(textarea.tagName).toBe("TEXTAREA");
    expect(textarea.value).toBe('{"chrome-devtools":{"command":["npx"]}}');
  });

  test("edit modal shows no Custom MCP servers field for a pi provider", async () => {
    const providers = [
      {
        id: "ai-1",
        name: "Pi",
        type: "pi",
        baseUrl: "http://pi.local",
        apiKey: "key",
        model: "gpt-4",
        isDefault: true,
        createdAt: "2025-01-01T00:00:00Z",
      },
    ];

    const requests: Array<{ url: string; method: string; body: unknown }> = [];
    // The pi adapter advertises an empty schema, so no config fields render.
    renderRouted(routingFetch({ providers, types: ["opencode", "pi"], schema: [], requests }));

    await waitFor(() => expect(screen.getByText("AI Providers")).toBeTruthy());

    fireEvent.click(screen.getByText("Edit"));
    await waitFor(() => expect(screen.getByText("Edit Provider")).toBeTruthy());

    // Let any config-schema fetch settle, then confirm the field is absent.
    await waitFor(() => {
      const schemaFetched = requests.some((r) => r.url.includes("config-schema"));
      expect(schemaFetched).toBe(true);
    });
    expect(screen.queryByLabelText("Custom MCP servers (JSON)")).toBeFalsy();
  });

  test("renders only the Custom MCP servers field, filtering out schema fields the save path can't persist", async () => {
    // The save path only round-trips customMcpServersJson, so any other schema
    // field the backend might advertise must not render (it would silently no-op).
    const schemaWithExtra = [
      {
        name: "temperature",
        type: ConfigFieldType.Number,
        label: "Temperature",
        required: false,
        defaultValue: 0.7,
        description: "Not persisted by this form.",
        options: null,
      },
      ...customMcpSchema,
    ];

    const providers = [
      {
        id: "ai-1",
        name: "OpenCode",
        type: "opencode",
        baseUrl: "http://opencode.local",
        apiKey: "key",
        model: "claude-3",
        isDefault: false,
        customMcpServersJson: '{"a":{"command":["npx"]}}',
        createdAt: "2025-02-01T00:00:00Z",
      },
    ];

    const requests: Array<{ url: string; method: string; body: unknown }> = [];
    renderRouted(
      routingFetch({ providers, types: ["opencode", "pi"], schema: schemaWithExtra, requests }),
    );

    await waitFor(() => expect(screen.getByText("AI Providers")).toBeTruthy());

    fireEvent.click(screen.getByText("Edit"));

    // The supported field renders…
    await screen.findByLabelText("Custom MCP servers (JSON)");
    // …but the unsupported extra field is filtered out.
    expect(screen.queryByLabelText("Temperature")).toBeFalsy();
  });

  test("round-trips the Custom MCP servers value into the save payload", async () => {
    const providers = [
      {
        id: "ai-1",
        name: "OpenCode",
        type: "opencode",
        baseUrl: "http://opencode.local",
        apiKey: "key",
        model: "claude-3",
        isDefault: false,
        customMcpServersJson: '{"old":{"command":["npx"]}}',
        createdAt: "2025-02-01T00:00:00Z",
      },
    ];

    const requests: Array<{ url: string; method: string; body: unknown }> = [];
    renderRouted(
      routingFetch({
        providers,
        types: ["opencode", "pi"],
        schema: customMcpSchema,
        onWrite: () => providers[0],
        requests,
      }),
    );

    await waitFor(() => expect(screen.getByText("AI Providers")).toBeTruthy());

    fireEvent.click(screen.getByText("Edit"));

    const textarea = await screen.findByLabelText("Custom MCP servers (JSON)");
    const newValue = '{"chrome-devtools":{"command":["npx","-y","chrome-devtools-mcp@latest"]}}';
    fireEvent.change(textarea, { target: { value: newValue } });

    fireEvent.click(screen.getByText("Update"));

    await waitFor(() => expect(screen.queryByText("Edit Provider")).toBeFalsy());

    const putReq = requests.find((r) => r.method === "PUT" && r.url.includes("/aiproviders/ai-1"));
    expect(putReq).toBeTruthy();
    // The edited value rides on the dedicated, non-secret field; the server folds
    // it into AiProvider.Config, preserving any other stored keys.
    expect((putReq!.body as { customMcpServersJson?: string }).customMcpServersJson).toBe(newValue);
  });

  test("edit modal renders the Extra CLI arguments field, seeds it and sends the edited value", async () => {
    const extraArgsField = {
      name: "extraArgs",
      type: ConfigFieldType.Textarea,
      label: "Extra CLI arguments",
      required: false,
      defaultValue: null,
      description: "Optional. Split like a shell command line.",
      options: null,
    };
    const providers = [
      {
        id: "ai-1",
        name: "Thinking",
        type: "claude-code",
        baseUrl: "",
        model: "",
        isDefault: false,
        customMcpServersJson: '{"a":{"command":["npx"]}}',
        extraArgs: "--effort high",
        createdAt: "2025-02-01T00:00:00Z",
      },
    ];

    const requests: Array<{ url: string; method: string; body: unknown }> = [];
    renderRouted(
      routingFetch({
        providers,
        types: ["claude-code"],
        schema: [...customMcpSchema, extraArgsField],
        onWrite: () => providers[0],
        requests,
      }),
    );

    await waitFor(() => expect(screen.getByText("AI Providers")).toBeTruthy());

    fireEvent.click(screen.getByText("Edit"));

    const textarea = (await screen.findByLabelText("Extra CLI arguments")) as HTMLTextAreaElement;
    expect(textarea.value).toBe("--effort high");
    const newValue = '--effort low --append-system-prompt "be brief"';
    fireEvent.change(textarea, { target: { value: newValue } });

    fireEvent.click(screen.getByText("Update"));

    await waitFor(() => expect(screen.queryByText("Edit Provider")).toBeFalsy());

    const putReq = requests.find((r) => r.method === "PUT" && r.url.includes("/aiproviders/ai-1"));
    expect(putReq).toBeTruthy();
    const body = putReq!.body as { extraArgs?: string; customMcpServersJson?: string };
    expect(body.extraArgs).toBe(newValue);
    expect(body.customMcpServersJson).toBe('{"a":{"command":["npx"]}}');
  });

  test("edit modal renders the Custom OpenCode config field, seeds it and sends the edited value", async () => {
    const opencodeConfigField = {
      name: "opencodeConfigJson",
      type: ConfigFieldType.Textarea,
      label: "Custom OpenCode config (JSON)",
      required: false,
      defaultValue: null,
      description: "Optional. Merged into the generated config.",
      options: null,
    };
    const providers = [
      {
        id: "ai-1",
        name: "Coder",
        type: "opencode",
        baseUrl: "https://models.example.com/v1",
        model: "m",
        isDefault: false,
        opencodeConfigJson: '{"instructions":["AGENTS.md"]}',
        createdAt: "2025-02-01T00:00:00Z",
      },
    ];

    const requests: Array<{ url: string; method: string; body: unknown }> = [];
    renderRouted(
      routingFetch({
        providers,
        types: ["opencode"],
        schema: [opencodeConfigField],
        onWrite: () => providers[0],
        requests,
      }),
    );

    await waitFor(() => expect(screen.getByText("AI Providers")).toBeTruthy());

    fireEvent.click(screen.getByText("Edit"));

    const textarea = (await screen.findByLabelText(
      "Custom OpenCode config (JSON)",
    )) as HTMLTextAreaElement;
    expect(textarea.value).toBe('{"instructions":["AGENTS.md"]}');
    const newValue = '{"instructions":["docs/rules.md"]}';
    fireEvent.change(textarea, { target: { value: newValue } });

    fireEvent.click(screen.getByText("Update"));

    await waitFor(() => expect(screen.queryByText("Edit Provider")).toBeFalsy());

    const putReq = requests.find((r) => r.method === "PUT" && r.url.includes("/aiproviders/ai-1"));
    expect(putReq).toBeTruthy();
    expect((putReq!.body as { opencodeConfigJson?: string }).opencodeConfigJson).toBe(newValue);
  });

  test("saving a claude-code provider keeps its model instead of wiping it", async () => {
    const providers = [
      {
        id: "ai-1",
        name: "Claude Max",
        type: "claude-code",
        baseUrl: "",
        apiKey: "",
        model: "opus",
        isDefault: true,
        createdAt: "2025-01-01T00:00:00Z",
      },
    ];

    const requests: Array<{ url: string; method: string; body: unknown }> = [];
    renderRouted(
      routingFetch({
        providers,
        types: ["claude-code", "pi"],
        schema: customMcpSchema,
        onWrite: () => providers[0],
        requests,
      }),
    );

    await waitFor(() => expect(screen.getByText("AI Providers")).toBeTruthy());

    fireEvent.click(screen.getByText("Edit"));

    // The stored model seeds the field rather than being hidden and blanked.
    const input = (await screen.findByLabelText("Model (optional)")) as HTMLInputElement;
    expect(input.value).toBe("opus");
    expect(input.required).toBe(false);

    fireEvent.change(input, { target: { value: "sonnet" } });
    fireEvent.click(screen.getByText("Update"));

    await waitFor(() => expect(screen.queryByText("Edit Provider")).toBeFalsy());

    const putReq = requests.find((r) => r.method === "PUT" && r.url.includes("/aiproviders/ai-1"));
    expect((putReq!.body as { model?: string }).model).toBe("sonnet");
    // Base URL is still the CLI's to own, so it keeps being blanked on save.
    expect((putReq!.body as { baseUrl?: string }).baseUrl).toBe("");
  });

  test("saving a claude-code provider sends the long-lived token typed into its field", async () => {
    const providers = [
      {
        id: "ai-1",
        name: "Claude Max",
        type: "claude-code",
        baseUrl: "",
        apiKey: "",
        hasApiKey: false,
        model: "opus",
        isDefault: true,
        createdAt: "2025-01-01T00:00:00Z",
      },
    ];
    const requests: Array<{ url: string; method: string; body: unknown }> = [];
    renderRouted(
      routingFetch({
        providers,
        types: ["claude-code", "pi"],
        schema: customMcpSchema,
        onWrite: () => providers[0],
        requests,
      }),
    );

    await waitFor(() => expect(screen.getByText("AI Providers")).toBeTruthy());
    expect(screen.getByText("(not set: open the terminal)")).toBeTruthy();

    fireEvent.click(screen.getByText("Edit"));
    const token = await screen.findByLabelText("Long-lived token (from claude setup-token)");
    fireEvent.change(token, { target: { value: "sk-ant-oat01-pasted" } });
    fireEvent.click(screen.getByText("Update"));

    await waitFor(() => expect(screen.queryByText("Edit Provider")).toBeFalsy());
    const putReq = requests.find((r) => r.method === "PUT" && r.url.includes("/aiproviders/ai-1"));
    expect((putReq!.body as { apiKey?: string }).apiKey).toBe("sk-ant-oat01-pasted");
  });

  test("shows which path each provider's credential takes, and nothing when the adapter does not say", async () => {
    const base = {
      baseUrl: "",
      apiKey: "",
      model: "",
      isDefault: false,
      createdAt: "2025-01-01T00:00:00Z",
    };
    serveProviders({
      providers: [
        { ...base, id: "a", name: "Via gateway", type: "codex", credentialPath: "gateway" },
        { ...base, id: "b", name: "Via copy", type: "pi", credentialPath: "read-only-copy" },
        { ...base, id: "c", name: "Unsaid", type: "opencode", credentialPath: null },
        { ...base, id: "d", name: "Unspoken", type: "opencode" },
      ],
    });
    renderProviders();

    await waitFor(() => expect(screen.getByText("AI Providers")).toBeTruthy());

    expect(screen.getByTestId("credential-path-a").textContent).toBe("Gateway");
    expect(screen.getByTestId("credential-path-b").textContent).toBe("Read-only copy");
    expect(screen.queryByTestId("credential-path-c")).toBeNull();
    expect(screen.queryByTestId("credential-path-d")).toBeNull();
    expect(screen.getAllByText("Credentials")).toHaveLength(2);
  });

  test("a provider type whose adapter declares no model support shows no model input", async () => {
    const providers = [
      {
        id: "ai-1",
        name: "Mystery",
        type: "mystery",
        baseUrl: "http://mystery.local",
        apiKey: "key",
        model: "",
        isDefault: true,
        createdAt: "2025-01-01T00:00:00Z",
      },
    ];

    const requests: Array<{ url: string; method: string; body: unknown }> = [];
    renderRouted(routingFetch({ providers, types: ["mystery"], schema: [], requests }));

    await waitFor(() => expect(screen.getByText("AI Providers")).toBeTruthy());

    fireEvent.click(screen.getByText("Edit"));
    await waitFor(() => expect(screen.getByText("Edit Provider")).toBeTruthy());

    expect(screen.getByLabelText("Base URL")).toBeTruthy();
    expect(screen.queryByLabelText("Model")).toBeFalsy();
    expect(screen.queryByLabelText("Model (optional)")).toBeFalsy();
  });

  test("a required-model provider marks the field required and sends the edited value", async () => {
    const providers = [
      {
        id: "ai-1",
        name: "Pi",
        type: "pi",
        baseUrl: "http://pi.local",
        apiKey: "key",
        model: "gpt-4",
        isDefault: true,
        createdAt: "2025-01-01T00:00:00Z",
      },
    ];

    const requests: Array<{ url: string; method: string; body: unknown }> = [];
    renderRouted(
      routingFetch({
        providers,
        types: ["pi"],
        schema: [],
        onWrite: () => providers[0],
        requests,
      }),
    );

    await waitFor(() => expect(screen.getByText("AI Providers")).toBeTruthy());

    fireEvent.click(screen.getByText("Edit"));

    const input = (await screen.findByLabelText("Model")) as HTMLInputElement;
    expect(input.required).toBe(true);
    expect(screen.queryByText(/Leave blank to use the CLI/)).toBeFalsy();

    fireEvent.change(input, { target: { value: "gpt-5" } });
    fireEvent.click(screen.getByText("Update"));

    await waitFor(() => expect(screen.queryByText("Edit Provider")).toBeFalsy());

    const putReq = requests.find((r) => r.method === "PUT" && r.url.includes("/aiproviders/ai-1"));
    expect((putReq!.body as { model?: string }).model).toBe("gpt-5");
  });

  test("a type stored in a different case still matches its adapter", async () => {
    // The API accepts "Claude-Code" and stores it verbatim while resolving the
    // adapter case-insensitively, so the form has to match it the same way.
    const providers = [
      {
        id: "ai-1",
        name: "Claude Max",
        type: "Claude-Code",
        baseUrl: "",
        apiKey: "",
        model: "opus",
        isDefault: true,
        createdAt: "2025-01-01T00:00:00Z",
      },
    ];

    const requests: Array<{ url: string; method: string; body: unknown }> = [];
    renderRouted(
      routingFetch({
        providers,
        types: ["claude-code"],
        schema: [],
        onWrite: () => providers[0],
        requests,
      }),
    );

    await waitFor(() => expect(screen.getByText("AI Providers")).toBeTruthy());

    fireEvent.click(screen.getByText("Edit"));

    const input = (await screen.findByLabelText("Model (optional)")) as HTMLInputElement;
    expect(input.value).toBe("opus");

    fireEvent.click(screen.getByText("Update"));
    await waitFor(() => expect(screen.queryByText("Edit Provider")).toBeFalsy());

    const putReq = requests.find((r) => r.method === "PUT" && r.url.includes("/aiproviders/ai-1"));
    expect((putReq!.body as { model?: string }).model).toBe("opus");
  });

  test("a CLI-auth type stored in a different case still hides the fields its CLI owns", async () => {
    // "COPILOT" is the copilot provider type as far as the API is concerned, so
    // the form must not offer Base URL / API key for it — and must not send a
    // Base URL back on save.
    const providers = [
      {
        id: "ai-1",
        name: "Copilot",
        type: "COPILOT",
        baseUrl: "http://stale.local",
        apiKey: "",
        model: "gpt-5",
        isDefault: true,
        createdAt: "2025-01-01T00:00:00Z",
      },
    ];

    const requests: Array<{ url: string; method: string; body: unknown }> = [];
    renderRouted(
      routingFetch({
        providers,
        types: ["copilot"],
        schema: [],
        onWrite: () => providers[0],
        requests,
      }),
    );

    await waitFor(() => expect(screen.getByText("AI Providers")).toBeTruthy());

    // The list row does not offer an API Key line for a CLI-auth provider.
    expect(screen.queryByText("API Key")).toBeFalsy();

    fireEvent.click(screen.getByText("Edit"));
    await waitFor(() => expect(screen.getByText("Edit Provider")).toBeTruthy());

    expect(screen.queryByLabelText("Base URL")).toBeFalsy();
    expect(screen.queryByLabelText("API Key")).toBeFalsy();
    expect(screen.getByLabelText("Model (optional)")).toBeTruthy();
    // The label still resolves to the Copilot wording, not the Claude Code one.
    const note = screen.getByText(
      (_, element) =>
        element?.className === "ap-cli-note" &&
        (element.textContent ?? "").includes("GitHub Copilot"),
    );
    expect(note).toBeTruthy();

    fireEvent.click(screen.getByText("Update"));
    await waitFor(() => expect(screen.queryByText("Edit Provider")).toBeFalsy());

    const putReq = requests.find((r) => r.method === "PUT" && r.url.includes("/aiproviders/ai-1"));
    expect((putReq!.body as { baseUrl?: string }).baseUrl).toBe("");
    expect((putReq!.body as { model?: string }).model).toBe("gpt-5");
  });

  test("a type no adapter declared keeps its stored model instead of losing it", async () => {
    // Nothing came back for this type — an unregistered one, or a list that
    // failed to load. That is not the same as an adapter saying Unsupported, so
    // an unrelated edit must not blank a model the form never showed.
    const providers = [
      {
        id: "ai-1",
        name: "Mystery",
        type: "mystery",
        baseUrl: "http://mystery.local",
        apiKey: "",
        model: "some-model",
        isDefault: true,
        createdAt: "2025-01-01T00:00:00Z",
      },
    ];

    const requests: Array<{ url: string; method: string; body: unknown }> = [];
    renderRouted(
      routingFetch({
        providers,
        types: ["pi"],
        schema: [],
        onWrite: () => providers[0],
        requests,
      }),
    );

    await waitFor(() => expect(screen.getByText("AI Providers")).toBeTruthy());

    fireEvent.click(screen.getByText("Edit"));
    await waitFor(() => expect(screen.getByText("Edit Provider")).toBeTruthy());

    expect(screen.queryByLabelText("Model")).toBeFalsy();
    expect(screen.queryByLabelText("Model (optional)")).toBeFalsy();

    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "Mystery renamed" } });
    fireEvent.click(screen.getByText("Update"));
    await waitFor(() => expect(screen.queryByText("Edit Provider")).toBeFalsy());

    const putReq = requests.find((r) => r.method === "PUT" && r.url.includes("/aiproviders/ai-1"));
    expect((putReq!.body as { model?: string }).model).toBe("some-model");
  });
});

describe("AI provider tags", () => {
  const taggedProviders = () => [
    {
      id: "ai-alpha",
      name: "Alpha",
      type: "claude-code",
      baseUrl: "",
      apiKey: "",
      model: "",
      isDefault: true,
      parallelism: 0,
      tags: ["Fast"],
      createdAt: "2025-01-01T00:00:00Z",
    },
    {
      id: "ai-beta",
      name: "Beta",
      type: "claude-code",
      baseUrl: "",
      apiKey: "",
      model: "",
      isDefault: false,
      parallelism: 0,
      tags: ["QA", "Thinking"],
      createdAt: "2025-01-02T00:00:00Z",
    },
  ];

  const splitTags = (value: string) =>
    value
      .split(",")
      .map((tag) => tag.trim())
      .filter((tag) => tag !== "");

  async function openEdit(providerName: string) {
    await waitFor(() => expect(screen.getByText(providerName)).toBeTruthy());
    const card = screen.getByText(providerName).closest(".ap-card") as HTMLElement;
    fireEvent.click(within(card).getByText("Edit"));
    await screen.findByText("Edit Provider");
    return screen.getByLabelText(/^Tags/) as HTMLInputElement;
  }

  test("each provider card shows its tags", async () => {
    const requests: Array<{ url: string; method: string; body: unknown }> = [];
    renderRouted(routingFetch({ providers: taggedProviders(), types: ["claude-code"], requests }));

    await waitFor(() => expect(screen.getByText("Beta")).toBeTruthy());

    const alpha = screen.getByText("Alpha").closest(".ap-card") as HTMLElement;
    const beta = screen.getByText("Beta").closest(".ap-card") as HTMLElement;
    expect(within(alpha).getByText("Fast")).toBeTruthy();
    expect(within(beta).getByText("QA")).toBeTruthy();
    expect(within(beta).getByText("Thinking")).toBeTruthy();
    expect(within(alpha).queryByText("QA")).toBeNull();
  });

  test("the edit form seeds the provider's tags and saves the edited list", async () => {
    const providers = taggedProviders();
    const requests: Array<{ url: string; method: string; body: unknown }> = [];
    renderRouted(
      routingFetch({
        providers,
        types: ["claude-code"],
        onWrite: () => providers[1],
        requests,
      }),
    );

    const input = await openEdit("Beta");
    expect(splitTags(input.value)).toEqual(["QA", "Thinking"]);

    fireEvent.change(input, { target: { value: " QA , Review,, " } });
    fireEvent.click(screen.getByText("Update"));
    await waitFor(() => expect(screen.queryByText("Edit Provider")).toBeFalsy());

    const put = requests.find((r) => r.method === "PUT" && r.url.includes("/aiproviders/ai-beta"));
    expect((put!.body as { tags?: string[] }).tags).toEqual(["QA", "Review"]);
  });

  test("clearing the tags field saves an empty list", async () => {
    const providers = taggedProviders();
    const requests: Array<{ url: string; method: string; body: unknown }> = [];
    renderRouted(
      routingFetch({ providers, types: ["claude-code"], onWrite: () => providers[1], requests }),
    );

    const input = await openEdit("Beta");
    fireEvent.change(input, { target: { value: "" } });
    fireEvent.click(screen.getByText("Update"));
    await waitFor(() => expect(screen.queryByText("Edit Provider")).toBeFalsy());

    const put = requests.find((r) => r.method === "PUT" && r.url.includes("/aiproviders/ai-beta"));
    expect((put!.body as { tags?: string[] }).tags).toEqual([]);
  });

  test("a new provider is created with the tags typed into the form", async () => {
    const requests: Array<{ url: string; method: string; body: unknown }> = [];
    renderRouted(
      routingFetch({
        providers: taggedProviders(),
        types: ["claude-code"],
        onWrite: () => ({}),
        requests,
      }),
    );

    await waitFor(() => expect(screen.getByText("Beta")).toBeTruthy());
    fireEvent.click(screen.getByText("+ New Provider"));
    await screen.findByText("New Provider");
    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "Gamma" } });
    fireEvent.change(screen.getByLabelText("Type"), { target: { value: "claude-code" } });
    fireEvent.change(screen.getByLabelText(/^Tags/), { target: { value: "Nightly, Docs" } });
    fireEvent.click(screen.getByText("Create"));
    await waitFor(() => expect(screen.queryByText("New Provider")).toBeFalsy());

    const post = requests.find((r) => r.method === "POST" && r.url.endsWith("/aiproviders"));
    expect((post!.body as { tags?: string[] }).tags).toEqual(["Nightly", "Docs"]);
  });

  test("warns before saving that a tag held by another provider will move from it", async () => {
    const requests: Array<{ url: string; method: string; body: unknown }> = [];
    renderRouted(routingFetch({ providers: taggedProviders(), types: ["claude-code"], requests }));

    const input = await openEdit("Beta");
    expect(screen.queryByText(/Saving moves/i)).toBeNull();

    // Held by Alpha, matched case-insensitively.
    fireEvent.change(input, { target: { value: "QA, Thinking, fast" } });

    expect(screen.getByText(/Saving moves fast from Alpha/i)).toBeTruthy();
    expect(requests.some((r) => r.method === "PUT")).toBe(false);
  });

  test("does not warn about tags the provider already holds or nobody holds", async () => {
    const requests: Array<{ url: string; method: string; body: unknown }> = [];
    renderRouted(routingFetch({ providers: taggedProviders(), types: ["claude-code"], requests }));

    const input = await openEdit("Alpha");
    fireEvent.change(input, { target: { value: "FAST, Brand-new" } });

    expect(screen.queryByText(/Saving moves/i)).toBeNull();
  });

  test.each([400, 409])("shows the server's %i error and keeps the form open", async (status) => {
    const message =
      status === 400
        ? "Tag 'a,b' must not contain a comma."
        : "Tag 'QA' was just taken by another provider.";
    const requests: Array<{ url: string; method: string; body: unknown }> = [];
    renderRouted(
      routingFetch({
        providers: taggedProviders(),
        types: ["claude-code"],
        onWrite: () => ({ error: message }),
        writeStatus: status,
        requests,
      }),
    );

    const input = await openEdit("Beta");
    fireEvent.change(input, { target: { value: "QA" } });
    fireEvent.click(screen.getByText("Update"));

    const escaped = message.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
    expect(await screen.findByText(new RegExp(escaped))).toBeTruthy();
    expect(screen.getByText("Edit Provider")).toBeTruthy();
  });
});

describe("a Codex provider", () => {
  test("signs in through its terminal, offers its MCP and CLI fields, and saves without a URL or key", async () => {
    const extraArgsField = {
      name: "extraArgs",
      type: ConfigFieldType.Textarea,
      label: "Extra CLI arguments",
      required: false,
      defaultValue: null,
      description: "Optional. Split like a shell command line.",
      options: null,
    };
    const requests: Array<{ url: string; method: string; body: unknown }> = [];
    renderRouted(
      routingFetch({
        types: ["opencode", "pi", "claude-code", "copilot", "codex"],
        schema: [...customMcpSchema, extraArgsField],
        requests,
      }),
    );

    await waitFor(() => expect(screen.getByText("AI Providers")).toBeTruthy());
    fireEvent.click(screen.getByText("+ New Provider"));
    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "Codex" } });
    fireEvent.change(screen.getByLabelText("Type"), { target: { value: "codex" } });

    expect(screen.queryByLabelText("Base URL")).toBeFalsy();
    expect(screen.queryByLabelText("API Key")).toBeFalsy();
    const note = screen.getByText(
      (_, element) =>
        element?.className === "ap-cli-note" &&
        (element.textContent ?? "").includes("Codex") &&
        (element.textContent ?? "").includes("Sign in with Device Code"),
    );
    expect(note.textContent).toContain("Open terminal");
    expect(note.textContent).not.toContain("GitHub Copilot");
    expect(within(note).getByText("Sign in with Device Code").tagName).toBe("STRONG");

    fireEvent.change(screen.getByLabelText("Model (optional)"), { target: { value: "gpt-5.5" } });
    fireEvent.change(await screen.findByLabelText("Custom MCP servers (JSON)"), {
      target: { value: '{"docs":{"command":["npx","docs-mcp"]}}' },
    });
    fireEvent.change(screen.getByLabelText("Extra CLI arguments"), {
      target: { value: '-c model_reasoning_effort="high"' },
    });
    fireEvent.click(screen.getByText("Create"));

    await waitFor(() =>
      expect(requests.some((r) => r.method === "POST" && r.url.includes("/aiproviders"))).toBe(
        true,
      ),
    );
    const body = requests.find((r) => r.method === "POST" && r.url.includes("/aiproviders"))!
      .body as Record<string, unknown>;
    expect(body.type).toBe("codex");
    expect(body.baseUrl).toBe("");
    expect(body.apiKey).toBe("");
    expect(body.model).toBe("gpt-5.5");
    expect(body.customMcpServersJson).toBe('{"docs":{"command":["npx","docs-mcp"]}}');
    expect(body.extraArgs).toBe('-c model_reasoning_effort="high"');
  });
});

describe("an Antigravity provider", () => {
  test("takes a Gemini API key and no Base URL, and saves the key it was given", async () => {
    const requests: Array<{ url: string; method: string; body: unknown }> = [];
    renderRouted(
      routingFetch({
        types: ["opencode", "pi", "claude-code", "copilot", "codex", "agy"],
        schema: customMcpSchema,
        requests,
      }),
    );

    await waitFor(() => expect(screen.getByText("AI Providers")).toBeTruthy());
    fireEvent.click(screen.getByText("+ New Provider"));
    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "Antigravity" } });
    fireEvent.change(screen.getByLabelText("Type"), { target: { value: "agy" } });

    expect(screen.queryByLabelText("Base URL")).toBeFalsy();
    expect(screen.queryByLabelText("API Key")).toBeFalsy();
    expect(
      screen.getByText((_, element) =>
        element?.className === "ap-cli-note"
          ? (element.textContent ?? "").includes("Google AI Studio") &&
            (element.textContent ?? "").includes("Open terminal")
          : false,
      ),
    ).toBeTruthy();

    fireEvent.change(screen.getByLabelText("Gemini API key"), { target: { value: "gemini-key" } });
    fireEvent.change(screen.getByLabelText("Model (optional)"), {
      target: { value: "gemini-3-flash-preview" },
    });
    fireEvent.click(screen.getByText("Create"));

    await waitFor(() =>
      expect(requests.some((r) => r.method === "POST" && r.url.includes("/aiproviders"))).toBe(
        true,
      ),
    );
    const body = requests.find((r) => r.method === "POST" && r.url.includes("/aiproviders"))!
      .body as Record<string, unknown>;
    expect(body.type).toBe("agy");
    expect(body.baseUrl).toBe("");
    expect(body.apiKey).toBe("gemini-key");
    expect(body.model).toBe("gemini-3-flash-preview");
  });
});

describe("a provider type whose adapter says its CLI signs in", () => {
  test("hides the fields the CLI owns and shows the CLI's own sign-in step, whatever the type", async () => {
    const providers = [
      {
        id: "ai-1",
        name: "Acme",
        type: "acme-cli",
        baseUrl: "http://stale.local",
        apiKey: "",
        model: "",
        isDefault: true,
        createdAt: "2025-01-01T00:00:00Z",
      },
    ];
    const requests: Array<{ url: string; method: string; body: unknown }> = [];
    renderRouted(
      routingFetch({
        providers,
        adapters: [
          {
            type: "ACME-CLI",
            modelSupport: "Optional",
            displayName: "Acme",
            cliAuth: { cliName: "Acme CLI", signInStep: "run `/auth` and pick **Device login**" },
          },
        ],
        onWrite: () => providers[0],
        requests,
      }),
    );

    await waitFor(() => expect(screen.getByText("AI Providers")).toBeTruthy());
    await waitFor(() => expect(screen.getByText("Edit")).toBeTruthy());
    // The list row offers no API Key line once the adapter says its CLI signs in.
    await waitFor(() => expect(screen.queryByText("API Key")).toBeFalsy());

    fireEvent.click(screen.getByText("Edit"));
    await waitFor(() => expect(screen.getByText("Edit Provider")).toBeTruthy());

    expect(screen.queryByLabelText("Base URL")).toBeFalsy();
    expect(screen.queryByLabelText("API Key")).toBeFalsy();
    const note = screen.getByText(
      (_, element) =>
        element?.className === "ap-cli-note" && (element.textContent ?? "").includes("Acme CLI"),
    );
    expect(within(note).getByText("/auth").tagName).toBe("CODE");
    expect(within(note).getByText("Device login").tagName).toBe("STRONG");
    expect(note.textContent).not.toContain("`");
    expect(note.textContent).not.toContain("**");
    expect(note.querySelector("p")).toBeNull();

    fireEvent.click(screen.getByText("Update"));
    await waitFor(() => expect(screen.queryByText("Edit Provider")).toBeFalsy());
    const putReq = requests.find((r) => r.method === "PUT" && r.url.includes("/aiproviders/ai-1"));
    expect((putReq!.body as { baseUrl?: string }).baseUrl).toBe("");
  });

  test("a type whose adapter declares no CLI sign-in keeps its Base URL and API key", async () => {
    const providers = [
      {
        id: "ai-1",
        name: "Copilot-ish",
        type: "copilot",
        baseUrl: "http://kept.local",
        apiKey: "",
        model: "",
        isDefault: true,
        createdAt: "2025-01-01T00:00:00Z",
      },
    ];
    const requests: Array<{ url: string; method: string; body: unknown }> = [];
    renderRouted(
      routingFetch({
        providers,
        adapters: [
          { type: "copilot", modelSupport: "Optional", displayName: "Copilot", cliAuth: null },
        ],
        onWrite: () => providers[0],
        requests,
      }),
    );

    await waitFor(() => expect(screen.getByText("Edit")).toBeTruthy());
    fireEvent.click(screen.getByText("Edit"));
    await waitFor(() => expect(screen.getByText("Edit Provider")).toBeTruthy());

    expect(screen.getByLabelText("Base URL")).toBeTruthy();
    expect(screen.getByLabelText("API Key")).toBeTruthy();
    expect(document.querySelector(".ap-cli-note")).toBeNull();
  });
});

describe("updating several coding agents at once", () => {
  const agent = (
    key: string,
    displayName: string,
    installedVersion: string | null,
    latestVersion: string,
  ) => ({
    key,
    displayName,
    npmPackage: key,
    installedVersion,
    latestVersion,
    updateAvailable: true,
    error: null,
  });
  const done = (a: ReturnType<typeof agent>) => ({
    ...a,
    installedVersion: a.latestVersion,
    updateAvailable: false,
  });
  const pi = agent("pi", "Pi", "0.80.1", "0.80.2");
  const opencode = agent("opencode", "OpenCode", "1.17.8", "1.17.9");
  const codex = agent("codex", "Codex", null, "0.162.1");

  /** Every agent's update request stays open until the test settles it. */
  function deferredUpdates() {
    const pending = new Map<string, (status: number, json: unknown) => void>();
    const fetchMock = vi.fn((url: string, init?: RequestInit) => {
      const update = /managedagents\/([^/]+)\/update/.exec(url);
      if (init?.method === "POST" && update) {
        return new Promise((resolve) => {
          pending.set(update[1], (status, json) =>
            resolve({
              ok: status < 400,
              status,
              text: () => Promise.resolve(JSON.stringify(json)),
            }),
          );
        });
      }
      if (url.includes("managedagents")) return jsonResponse([pi, opencode, codex]);
      if (url.includes("AgentAdapters")) return jsonResponse(adapterList(["opencode", "pi"]));
      return jsonResponse([]);
    });
    const settle = async (key: string, status: number, json: unknown) => {
      await act(async () => pending.get(key)!(status, json));
    };
    return { fetchMock, settle };
  }

  const row = (name: string) =>
    screen.getByText(name, { selector: ".ap-agent-name" }).closest(".ap-agent-row") as HTMLElement;
  const action = (name: string) => within(row(name)).getByRole("button") as HTMLButtonElement;

  function expectBusy(name: string, label: string) {
    expect(action(name).textContent).toBe(label);
    expect(action(name).disabled).toBe(true);
  }

  test("each clicked agent stays busy until its own request settles, and a failure shows on its row only", async () => {
    const { fetchMock, settle } = deferredUpdates();
    renderPage(fetchMock as unknown as ReturnType<typeof vi.fn>);
    await openAgentsPopover();

    fireEvent.click(action("Pi"));
    fireEvent.click(action("OpenCode"));
    fireEvent.click(action("Codex"));

    expectBusy("Pi", "Updating…");
    expectBusy("OpenCode", "Updating…");
    expectBusy("Codex", "Installing…");

    await settle("pi", 200, done(pi));

    expect(within(row("Pi")).getByText("Up to date")).toBeTruthy();
    expectBusy("OpenCode", "Updating…");
    expectBusy("Codex", "Installing…");

    // Closing and reopening the menu keeps the updates still in flight.
    const menu = screen.getByRole("button", { name: "Installed agents" });
    fireEvent.click(menu);
    expect(screen.queryByText("OpenCode", { selector: ".ap-agent-name" })).toBeNull();
    fireEvent.click(menu);
    expectBusy("OpenCode", "Updating…");
    expectBusy("Codex", "Installing…");

    await settle("opencode", 502, { error: "npm install failed" });

    expect(within(row("OpenCode")).getByText("npm install failed")).toBeTruthy();
    expect(action("OpenCode").textContent).toBe("Update to 1.17.9");
    expect(action("OpenCode").disabled).toBe(false);
    expectBusy("Codex", "Installing…");
    expect(within(row("Pi")).queryByText("npm install failed")).toBeNull();
    expect(within(row("Codex")).queryByText("npm install failed")).toBeNull();

    await settle("codex", 200, done(codex));

    expect(within(row("Codex")).getByText("Up to date")).toBeTruthy();
    expect(within(row("OpenCode")).getByText("npm install failed")).toBeTruthy();
  });

  test("an agent's own retry clears its error without touching another agent's", async () => {
    const { fetchMock, settle } = deferredUpdates();
    renderPage(fetchMock as unknown as ReturnType<typeof vi.fn>);
    await openAgentsPopover();

    fireEvent.click(action("Pi"));
    fireEvent.click(action("OpenCode"));
    await settle("pi", 502, { error: "pi registry down" });
    await settle("opencode", 502, { error: "opencode registry down" });

    fireEvent.click(action("Pi"));

    expectBusy("Pi", "Updating…");
    expect(within(row("Pi")).queryByText("pi registry down")).toBeNull();
    expect(within(row("OpenCode")).getByText("opencode registry down")).toBeTruthy();
    expect(action("OpenCode").disabled).toBe(false);
  });
});
