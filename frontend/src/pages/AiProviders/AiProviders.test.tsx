import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { render, screen, waitFor, fireEvent, cleanup, within } from "@testing-library/react";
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
    canSignIn: type !== "opencode",
  }));
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const extraArgsSchema = [
  {
    name: "extraArgs",
    type: ConfigFieldType.Textarea,
    label: "Extra CLI arguments",
    required: false,
    defaultValue: null,
    description: "Optional. Split like a shell command line.",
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
  onWrite?: (url: string, init: RequestInit) => unknown;
  writeStatus?: number;
  requests: Array<{ url: string; method: string; body: unknown }>;
}) {
  const {
    providers = [],
    types = [],
    adapters,
    schema = [],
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
    if (method === "GET" && url.includes("aiproviders")) return ok(providers);
    if (method === "GET" && url.includes("/aiagents")) return ok([]);
    // What the server answers for unsaved settings: here, one entry whenever its key is in them.
    if (url.endsWith("/aiproviders/not-used"))
      return ok({
        notUsed: String(body.settings).includes("apiKeyHelper") ? ["apiKeyHelper"] : [],
      });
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

interface Backend {
  providers: Record<string, unknown>[];
  types: string[];
}

/** A backend holding `providers`, applying each create and update to them. */
function serveProviders(init: Partial<Backend> = {}) {
  const backend: Backend = {
    providers: [],
    types: ["opencode", "pi"],
    ...init,
  };
  const calls = stubFetch(({ method, path, body }) => {
    const lower = path.toLowerCase();
    const provider = /\/aiproviders\/([^/]+)$/.exec(lower);
    if (method === "GET" && lower.includes("config-schema")) return respond(200, []);
    if (method === "GET" && lower.endsWith("/agentadapters"))
      return respond(200, adapterList(backend.types));
    if (method === "GET" && lower.endsWith("/aiproviders")) return respond(200, backend.providers);
    if (method === "GET" && lower.endsWith("/aiagents")) return respond(200, []);
    if (method === "POST" && lower.endsWith("/aiproviders")) {
      const created = {
        id: "ai-new-1",
        createdAt: "2025-03-01T00:00:00Z",
        ...body,
      };
      backend.providers = [...backend.providers, created];
      return respond(201, created);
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

describe("AI Providers page", () => {
  test("says that loading failed, until a later load succeeds", async () => {
    let down = true;
    const provider = {
      id: "ai-pi",
      name: "pi",
      type: "pi",
      baseUrl: "https://llm.example.com",
      apiKey: "",
      model: "m",
      createdAt: "2025-01-01T00:00:00Z",
    };
    stubFetch(({ method, path }) => {
      const lower = path.toLowerCase();
      if (method === "PUT") return respond(200, provider);
      if (lower.endsWith("/agentadapters"))
        return down
          ? respond(500, { error: "Database is down" })
          : respond(200, adapterList(["pi"]));
      if (lower.endsWith("/aiproviders")) return respond(200, [provider]);
      return respond(200, []);
    });
    renderProviders();
    expect((await screen.findByText("Database is down")).getAttribute("role")).toBe("alert");

    down = false;
    fireEvent.click(await screen.findByRole("button", { name: "Edit" }));
    fireEvent.click(screen.getByRole("button", { name: "Update" }));
    await waitFor(() => expect(screen.queryByText("Database is down")).toBeNull());
  });

  test("offers Sign in only on a provider whose type has a sign-in", async () => {
    serveProviders({
      providers: ["opencode", "pi"].map((type) => ({
        id: `ai-${type}`,
        name: type,
        type,
        apiKey: "",
        model: "",
        createdAt: "2025-01-01T00:00:00Z",
      })),
    });
    renderProviders();

    const pi = within(await screen.findByRole("region", { name: "pi" }));
    const openCode = within(screen.getByRole("region", { name: "opencode" }));
    expect(await pi.findByRole("button", { name: "Sign in" })).toBeTruthy();
    expect(openCode.queryByRole("button", { name: "Sign in" })).toBeNull();
    expect(openCode.getByRole("button", { name: "Configure in CLI" })).toBeTruthy();
  });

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

    fireEvent.change(screen.getByLabelText("Settings (JSON)"), {
      target: { value: '{"model":"gemini-pro"}' },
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
      settings: '{"model":"gemini-pro"}',
    });
  });

  test("selecting the copilot CLI-auth type hides the auth fields but keeps the settings", async () => {
    serveProviders({ types: ["opencode", "pi", "claude-code", "copilot"] });
    renderProviders();

    await waitFor(() => {
      expect(screen.getByText("AI Providers")).toBeTruthy();
    });

    fireEvent.click(screen.getByText("+ New Provider"));
    await waitFor(() => {
      expect(screen.getByText("New Provider")).toBeTruthy();
    });

    // Base URL and API Key are shown until a CLI-auth type is picked.
    expect(screen.getByLabelText("Base URL")).toBeTruthy();

    fireEvent.change(screen.getByLabelText("Type"), {
      target: { value: "copilot" },
    });

    // CLI-auth: the fields the CLI owns disappear and the login note takes their place.
    expect(screen.queryByLabelText("Base URL")).toBeFalsy();
    expect(screen.queryByLabelText("API Key")).toBeFalsy();
    expect(screen.getByLabelText("Settings (JSON)")).toBeTruthy();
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
    });
  });

  const laidOut =
    '{\n  "model": "gpt-4",\n  "t": 30.0,\n  "n": 12345678901234567890,\n  "e": {},\n  "a": [\n    "x,{"\n  ]\n}';

  test.each([
    ["an edited value is sent", '{"model":"gpt-5"}', false],
    ["an untouched one is left out, keeping what could not be converted", null, false],
    ["dismissing what could not be converted sends them as they are", null, true],
  ])("shows the stored settings laid out, and %s", async (_, typed, dismiss) => {
    const providers = [
      {
        id: "ai-1",
        name: "Pi",
        type: "pi",
        baseUrl: "http://pi.local",
        apiKey: "key",
        model: "gpt-4",
        settings: '{"model":"gpt-4","t":30.0,"n":12345678901234567890,"e":{},"a":["x,{"]}',
        settingsProblem: "Custom MCP servers: {broken",
        createdAt: "2025-02-01T00:00:00Z",
      },
    ];
    const requests: Array<{ url: string; method: string; body: unknown }> = [];
    renderRouted(routingFetch({ providers, types: ["pi"], onWrite: () => providers[0], requests }));
    await waitFor(() => expect(screen.getByText(/is not used/)).toBeTruthy());

    fireEvent.click(screen.getByText("Edit"));
    const settings = (await screen.findByLabelText("Settings (JSON)")) as HTMLTextAreaElement;
    expect(settings.value).toBe(laidOut);
    expect(screen.getByText("Custom MCP servers: {broken")).toBeTruthy();
    expect(screen.getByText(/only agents with a model of their own can run/)).toBeTruthy();
    // An entry ILD sets itself is named as it is typed, and nothing stops the save.
    fireEvent.change(settings, { target: { value: '{"apiKeyHelper":"x"}' } });
    expect(await screen.findByText(/ILD sets these itself.*apiKeyHelper/)).toBeTruthy();
    fireEvent.change(settings, { target: { value: laidOut } });
    await waitFor(() => expect(screen.queryByText(/ILD sets these itself/)).toBeNull());
    if (typed) fireEvent.change(settings, { target: { value: typed } });
    if (dismiss) {
      fireEvent.click(screen.getByRole("button", { name: "Dismiss" }));
      expect(screen.queryByText("Custom MCP servers: {broken")).toBeNull();
    }

    fireEvent.click(screen.getByText("Update"));
    await waitFor(() => expect(screen.queryByText("Edit Provider")).toBeFalsy());

    const body = requests.find((r) => r.method === "PUT")!.body as { settings?: string };
    expect(body.settings).toBe(typed ?? (dismiss ? laidOut : undefined));
  });

  test("edit modal renders the Extra CLI arguments field, seeds it and sends the edited value", async () => {
    const providers = [
      {
        id: "ai-1",
        name: "Thinking",
        type: "claude-code",
        baseUrl: "",
        model: "",
        extraArgs: "--effort high",
        createdAt: "2025-02-01T00:00:00Z",
      },
    ];

    const requests: Array<{ url: string; method: string; body: unknown }> = [];
    renderRouted(
      routingFetch({
        providers,
        types: ["claude-code"],
        schema: extraArgsSchema,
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
    expect((putReq!.body as { extraArgs?: string }).extraArgs).toBe(newValue);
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
        onWrite: () => providers[0],
        requests,
      }),
    );

    await waitFor(() => expect(screen.getByText("AI Providers")).toBeTruthy());
    expect(screen.getByText("(not set: use Sign in)")).toBeTruthy();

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
  });
});

describe("a Codex provider", () => {
  test("signs in through its terminal, offers its settings and CLI arguments, and saves without a URL or key", async () => {
    const requests: Array<{ url: string; method: string; body: unknown }> = [];
    renderRouted(
      routingFetch({
        types: ["opencode", "pi", "claude-code", "copilot", "codex"],
        schema: extraArgsSchema,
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
    expect(note.textContent).toContain("then use Sign in; it works only after that");
    expect(note.textContent).not.toContain("GitHub Copilot");
    expect(within(note).getByText("Sign in with Device Code").tagName).toBe("STRONG");

    fireEvent.change(screen.getByLabelText("Settings (JSON)"), {
      target: { value: '{"model":"gpt-5.5"}' },
    });
    fireEvent.change(await screen.findByLabelText("Extra CLI arguments"), {
      target: { value: '-c model_reasoning_effort="high"' },
    });
    fireEvent.click(screen.getByText("Create"));

    await waitFor(() =>
      expect(requests.some((r) => r.method === "POST" && r.url.endsWith("/aiproviders"))).toBe(
        true,
      ),
    );
    const body = requests.find((r) => r.method === "POST" && r.url.endsWith("/aiproviders"))!
      .body as Record<string, unknown>;
    expect(body.type).toBe("codex");
    expect(body.baseUrl).toBe("");
    expect(body.apiKey).toBe("");
    expect(body.settings).toBe('{"model":"gpt-5.5"}');
    expect(body.extraArgs).toBe('-c model_reasoning_effort="high"');
  });
});

describe("an Antigravity provider", () => {
  test("takes a Gemini API key and no Base URL, and saves the key it was given", async () => {
    const requests: Array<{ url: string; method: string; body: unknown }> = [];
    renderRouted(
      routingFetch({
        types: ["opencode", "pi", "claude-code", "copilot", "codex", "agy"],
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
            (element.textContent ?? "").includes("use Sign in")
          : false,
      ),
    ).toBeTruthy();

    fireEvent.change(screen.getByLabelText("Gemini API key"), { target: { value: "gemini-key" } });
    fireEvent.change(screen.getByLabelText("Settings (JSON)"), {
      target: { value: '{"model":"gemini-3-flash-preview"}' },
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
    expect(body.settings).toBe('{"model":"gemini-3-flash-preview"}');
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
            canSignIn: true,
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
          {
            type: "copilot",
            modelSupport: "Optional",
            displayName: "Copilot",
            cliAuth: null,
            canSignIn: true,
          },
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
