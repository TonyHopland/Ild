import { afterEach, beforeEach, describe, expect, test, vi } from "vite-plus/test";
import { render, screen, waitFor, fireEvent, cleanup, within } from "@testing-library/react";
import { MemoryRouter } from "react-router";
import { AuthContext } from "../../hooks/useAuth";
import Repositories from "./index";
import * as services from "../../services/auth";
import { deferred, reply } from "../../test-support";

const availableTypes = [{ type: "Forgejo" }, { type: "GitHub" }];

beforeEach(() => {
  vi.spyOn(services.packageFeedService, "list").mockResolvedValue([]);
});

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

type Row = Record<string, unknown>;

function routedFetch(
  state: { providers: Row[]; repos: Row[] },
  onTest: (id: string) => Promise<Response> = () => Promise.resolve(reply(404)),
  onRepoTest: (id: string) => Promise<Response> = () => Promise.resolve(reply(404)),
) {
  return vi.fn().mockImplementation((url: string, init?: RequestInit) => {
    const method = init?.method ?? "GET";
    const later = () => new Date(Date.now() + 60_000).toISOString();

    const providerTest = /\/remoteproviders\/([^/]+)\/test$/.exec(url);
    if (providerTest && method === "POST") return onTest(providerTest[1]);
    const repoTest = /\/repositories\/([^/]+)\/test$/.exec(url);
    if (repoTest && method === "POST") return onRepoTest(repoTest[1]);

    if (url.includes("/remoteproviders/types")) return Promise.resolve(reply(200, availableTypes));
    const oneProvider = /\/remoteproviders\/([^/?]+)$/.exec(url);
    if (oneProvider && method === "PUT") {
      const body = JSON.parse((init?.body as string | undefined) ?? "{}");
      state.providers = state.providers.map((p) =>
        p.id === oneProvider[1] ? { ...p, ...body, updatedAt: later() } : p,
      );
      const updated = state.providers.find((p) => p.id === oneProvider[1]);
      return Promise.resolve(reply(200, updated));
    }
    if (url.includes("/remoteproviders") && method === "POST") {
      const body = JSON.parse((init?.body as string | undefined) ?? "{}");
      const created = { ...body, id: `prov-${state.providers.length + 1}`, createdAt: later() };
      state.providers = [...state.providers, created];
      return Promise.resolve(reply(201, created));
    }
    if (url.includes("/remoteproviders")) return Promise.resolve(reply(200, state.providers));

    if (/\/repositories\/[^/]+\/preview-env$/.test(url))
      return Promise.resolve(reply(200, { previewEnv: null }));
    const oneRepo = /\/repositories\/([^/?]+)$/.exec(url);
    if (oneRepo && method === "PUT") {
      state.repos = state.repos.map((r) =>
        r.id === oneRepo[1] ? { ...r, updatedAt: later() } : r,
      );
      const updated = state.repos.find((r) => r.id === oneRepo[1]);
      return Promise.resolve(reply(200, updated));
    }
    if (url.includes("/repositories") && method === "GET")
      return Promise.resolve(reply(200, state.repos));
    return Promise.resolve(reply(404));
  });
}

function renderPage(fetchMock: ReturnType<typeof routedFetch>, path = "/repositories") {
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
    <MemoryRouter initialEntries={[path]}>
      <AuthContext.Provider value={authValue}>
        <Repositories />
      </AuthContext.Provider>
    </MemoryRouter>,
  );
}

function provider(id: string, name: string, extra: Row = {}): Row {
  return {
    id,
    name,
    type: "Forgejo",
    baseUrl: `https://${id}.example.com`,
    apiKey: "***",
    hasApiKey: true,
    createdAt: "2025-01-01T00:00:00Z",
    updatedAt: null,
    ...extra,
  };
}

function repo(id: string, name: string, remoteProviderId: string): Row {
  return {
    id,
    name,
    cloneUrl: `https://git.example.com/${name}.git`,
    remoteProviderId,
    defaultBranch: "main",
    createdAt: "2025-01-01T00:00:00Z",
    updatedAt: null,
  };
}

function card(name: string): HTMLElement {
  return screen.getByRole("region", { name });
}

function repoRow(name: string): HTMLElement {
  return screen.getByText(name).closest(".repo-row") as HTMLElement;
}

describe("Repositories page — providers", () => {
  test("each provider is a card holding its own repositories", async () => {
    renderPage(
      routedFetch({
        providers: [
          provider("prov-1", "Alpha Forge"),
          provider("prov-2", "Beta Forge", { type: "GitHub" }),
        ],
        repos: [repo("repo-1", "alpha-app", "prov-1"), repo("repo-2", "beta-app", "prov-2")],
      }),
    );
    await waitFor(() => expect(screen.getByText("Alpha Forge")).toBeTruthy());

    expect(within(card("Alpha Forge")).getByText("https://prov-1.example.com")).toBeTruthy();
    expect(within(card("Alpha Forge")).getByText("Forgejo")).toBeTruthy();
    expect(within(card("Alpha Forge")).getByText("Repositories (1)")).toBeTruthy();
    expect(within(card("Alpha Forge")).getByText("alpha-app")).toBeTruthy();
    expect(within(card("Alpha Forge")).queryByText("beta-app")).toBeNull();
    expect(within(card("Beta Forge")).getByText("GitHub")).toBeTruthy();
    expect(within(card("Beta Forge")).getByText("beta-app")).toBeTruthy();
  });

  test("the API key is masked", async () => {
    renderPage(
      routedFetch({
        providers: [provider("prov-1", "Alpha Forge", { apiKey: "super-secret-api-key" })],
        repos: [],
      }),
    );
    await waitFor(() => expect(screen.getByText("Alpha Forge")).toBeTruthy());

    expect(screen.queryByText("super-secret-api-key")).toBeNull();
    expect(screen.getByText("••••••••")).toBeTruthy();
  });

  test("a provider without repositories says so", async () => {
    renderPage(routedFetch({ providers: [provider("prov-1", "Alpha Forge")], repos: [] }));
    await waitFor(() => expect(screen.getByText("Alpha Forge")).toBeTruthy());

    expect(within(card("Alpha Forge")).getByText("Repositories (0)")).toBeTruthy();
    expect(within(card("Alpha Forge")).getByText("No repositories yet.")).toBeTruthy();
  });

  test("with no providers the page asks for one first", async () => {
    renderPage(routedFetch({ providers: [], repos: [] }));

    await screen.findByText("Add a remote provider first — repositories are added under one.");
    expect(screen.getAllByRole("button", { name: "+ New provider" })).toHaveLength(1);
    expect(screen.queryByRole("button", { name: "+ Add repository" })).toBeNull();
  });

  test("a repository whose provider is not in the list still shows", async () => {
    renderPage(
      routedFetch({
        providers: [provider("prov-1", "Alpha Forge")],
        repos: [repo("repo-1", "lost-app", "prov-gone")],
      }),
    );
    await waitFor(() => expect(screen.getByText("Alpha Forge")).toBeTruthy());

    expect(within(card("Provider not found")).getByText("lost-app")).toBeTruthy();
    expect(within(card("Alpha Forge")).queryByText("lost-app")).toBeNull();
  });

  test("a repository whose provider is past the first page sits under that provider", async () => {
    const providers = Array.from({ length: 501 }, (_, i) => provider(`prov-${i}`, `Forge ${i}`));
    const fetchMock = routedFetch({ providers, repos: [repo("repo-1", "late-app", "prov-500")] });
    const route = fetchMock.getMockImplementation()!;
    fetchMock.mockImplementation((url: string, init?: RequestInit) => {
      const list = /\/remoteproviders(?:\?skip=(\d+)&take=(\d+))?$/.exec(url);
      if (!list || (init?.method ?? "GET") !== "GET") return route(url, init);
      const skip = Number(list[1] ?? 0);
      return Promise.resolve(reply(200, providers.slice(skip, skip + Number(list[2] ?? 100))));
    });
    renderPage(fetchMock);

    const providerOf = (name: string) =>
      screen.getByText(name).closest("section")?.getAttribute("aria-label");
    await waitFor(() => expect(providerOf("late-app")).toBe("Forge 500"));
    expect(document.querySelectorAll("section.provider-card")).toHaveLength(501);
  });

  test("Add repository opens the repository form with that provider chosen", async () => {
    renderPage(
      routedFetch({
        providers: [provider("prov-1", "Alpha Forge"), provider("prov-2", "Beta Forge")],
        repos: [],
      }),
    );
    await waitFor(() => expect(screen.getByText("Beta Forge")).toBeTruthy());

    fireEvent.click(within(card("Beta Forge")).getByRole("button", { name: "+ Add repository" }));
    await screen.findByText("New Repository");

    expect((screen.getByLabelText("Remote Provider") as HTMLSelectElement).value).toBe("prov-2");
  });

  test("the create form offers the server's types and posts the provider", async () => {
    const state = { providers: [] as Row[], repos: [] as Row[] };
    const fetchMock = routedFetch(state);
    renderPage(fetchMock);

    fireEvent.click(await screen.findByRole("button", { name: "+ New provider" }));
    await screen.findByText("New Provider");
    await screen.findByRole("option", { name: "GitHub" });

    expect(screen.queryByRole("option", { name: "GitLab" })).toBeNull();

    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "GitHub" } });
    fireEvent.change(screen.getByLabelText("Type"), { target: { value: "GitHub" } });
    fireEvent.change(screen.getByLabelText("Base URL"), {
      target: { value: "https://github.com" },
    });
    fireEvent.click(screen.getByText("Create"));

    await waitFor(() => expect(screen.queryByText("New Provider")).toBeNull());
    const postCall = fetchMock.mock.calls.find(
      ([url, options]) => String(url).endsWith("/remoteproviders") && options?.method === "POST",
    );
    expect(postCall).toBeTruthy();
    expect(JSON.parse(String(postCall?.[1]?.body ?? "{}"))).toEqual({
      name: "GitHub",
      type: "GitHub",
      baseUrl: "https://github.com",
      apiKey: "",
      commitName: "",
      commitEmail: "",
    });

    await waitFor(() => expect(card("GitHub")).toBeTruthy());
    expect(
      screen.queryByText("Add a remote provider first — repositories are added under one."),
    ).toBeNull();
  });

  test("the edit form pre-fills the provider and saves it", async () => {
    const fetchMock = routedFetch({
      providers: [provider("prov-1", "Forgejo")],
      repos: [],
    });
    renderPage(fetchMock);
    await screen.findByRole("region", { name: "Forgejo" });

    fireEvent.click(within(card("Forgejo")).getByRole("button", { name: "Edit" }));
    await screen.findByText("Edit Provider");

    const nameInput = screen.getByLabelText("Name") as HTMLInputElement;
    expect(nameInput.value).toBe("Forgejo");
    expect((screen.getByLabelText("API Key") as HTMLInputElement).placeholder).toBe("(unchanged)");

    fireEvent.change(nameInput, { target: { value: "Forgejo Updated" } });
    fireEvent.click(screen.getByText("Update"));

    await waitFor(() => expect(screen.queryByText("Edit Provider")).toBeNull());
    expect(fetchMock).toHaveBeenCalledWith(
      expect.stringContaining("/remoteproviders/prov-1"),
      expect.objectContaining({ method: "PUT" }),
    );
    await waitFor(() => expect(card("Forgejo Updated")).toBeTruthy());
  });

  test("the edit form saves a commit identity, and sends it empty to clear it", async () => {
    const fetchMock = routedFetch({
      providers: [
        provider("prov-1", "Forgejo", { commitName: "Ada", commitEmail: "ada@example.test" }),
      ],
      repos: [],
    });
    renderPage(fetchMock);
    await screen.findByRole("region", { name: "Forgejo" });

    for (const [commitName, commitEmail] of [
      ["Grace", "grace@example.test"],
      ["", ""],
    ]) {
      fireEvent.click(within(card("Forgejo")).getByRole("button", { name: "Edit" }));
      await screen.findByText("Edit Provider");
      fireEvent.change(screen.getByLabelText("Commit name (optional)"), {
        target: { value: commitName },
      });
      fireEvent.change(screen.getByLabelText("Commit email (optional)"), {
        target: { value: commitEmail },
      });
      fireEvent.click(screen.getByText("Update"));
      await waitFor(() => expect(screen.queryByText("Edit Provider")).toBeNull());

      const [, init] = fetchMock.mock.calls
        .filter(([, init]) => init?.method === "PUT")
        .slice(-1)[0];
      expect(JSON.parse(init!.body as string)).toMatchObject({ commitName, commitEmail });
    }
  });

  test("lists that fail to load say so instead of asking for a first provider, and Retry loads them", async () => {
    const fetchMock = routedFetch({ providers: [provider("prov-1", "Alpha Forge")], repos: [] });
    const route = fetchMock.getMockImplementation()!;
    let failProviders = true;
    fetchMock.mockImplementation((url: string, init?: RequestInit) =>
      /\/remoteproviders\?/.test(url) && failProviders
        ? Promise.resolve(reply(503, { error: "database unavailable" }))
        : route(url, init),
    );
    renderPage(fetchMock);

    await screen.findByText(/Couldn't load the providers and repositories: database unavailable/);
    expect(
      screen.queryByText("Add a remote provider first — repositories are added under one."),
    ).toBeNull();

    failProviders = false;
    fireEvent.click(screen.getByRole("button", { name: "Retry" }));

    await screen.findByRole("region", { name: "Alpha Forge" });
    expect(screen.queryByText(/Couldn't load the providers and repositories/)).toBeNull();
  });
  test("a retry in flight keeps the error up rather than an empty list", async () => {
    const fetchMock = routedFetch({ providers: [provider("prov-1", "Alpha Forge")], repos: [] });
    const route = fetchMock.getMockImplementation()!;
    let providerList: () => Promise<Response> = () =>
      Promise.resolve(reply(503, { error: "database unavailable" }));
    fetchMock.mockImplementation((url: string, init?: RequestInit) =>
      /\/remoteproviders\?/.test(url) ? providerList() : route(url, init),
    );
    renderPage(fetchMock);
    await screen.findByText(/Couldn't load the providers and repositories/);

    const retry = deferred<Response>();
    providerList = () => retry.promise;
    fireEvent.click(screen.getByRole("button", { name: "Retry" }));

    const retrying = await screen.findByRole("button", { name: "Retrying…" });
    expect((retrying as HTMLButtonElement).disabled).toBe(true);
    expect(screen.getByText(/Couldn't load the providers and repositories/)).toBeTruthy();
    expect(
      screen.queryByText("Add a remote provider first — repositories are added under one."),
    ).toBeNull();

    retry.resolve(reply(200, [provider("prov-1", "Alpha Forge")]));
    await screen.findByRole("region", { name: "Alpha Forge" });
    expect(screen.queryByText(/Couldn't load the providers and repositories/)).toBeNull();
  });
});

describe("Repositories page — issues of a repository", () => {
  const withIssuesElsewhere = {
    ...repo("repo-1", "alpha-app", "prov-1"),
    issueProviderId: "prov-2",
    issueProject: "contoso/Backlog",
  };

  test("the choice is hidden while there is only the code's provider", async () => {
    renderPage(routedFetch({ providers: [provider("prov-1", "Alpha Forge")], repos: [] }));

    fireEvent.click(await screen.findByRole("button", { name: "+ Add repository" }));

    expect(screen.getByLabelText("Default Branch")).toBeTruthy();
    expect(screen.queryByLabelText("Issues")).toBeNull();
  });

  test("a second provider brings the choice, with a hint, once one is chosen for the code", async () => {
    renderPage(
      routedFetch({
        providers: [provider("prov-1", "Alpha Forge"), provider("prov-2", "Beta Forge")],
        repos: [],
      }),
    );

    fireEvent.click((await screen.findAllByRole("button", { name: "+ Add repository" }))[0]);

    const issues = screen.getByLabelText("Issues");
    expect(document.getElementById(issues.getAttribute("aria-describedby")!)!.textContent).toBe(
      "Where this repository's issues are, if not with its code.",
    );

    fireEvent.change(screen.getByLabelText("Remote Provider"), { target: { value: "" } });
    expect(screen.queryByLabelText("Issues")).toBeNull();
  });

  test("saving with no providers loaded keeps the stored provider and project", async () => {
    const fetchMock = routedFetch({ providers: [], repos: [withIssuesElsewhere] });
    renderPage(fetchMock);

    fireEvent.click(await screen.findByRole("button", { name: "Edit" }));
    expect(screen.queryByLabelText("Issues")).toBeNull();
    expect(screen.queryByLabelText("Issue project")).toBeNull();
    fireEvent.click(screen.getByRole("button", { name: "Update" }));

    await waitFor(() => {
      const put = fetchMock.mock.calls.find(([, init]) => init?.method === "PUT");
      expect(JSON.parse(put![1]!.body as string)).toMatchObject({
        issueProviderId: "prov-2",
        issueProject: "contoso/Backlog",
      });
    });
  });
});

describe("Repositories page — provider form", () => {
  test("it is a named modal dialog with a labelled close button", async () => {
    renderPage(routedFetch({ providers: [], repos: [] }));
    fireEvent.click(await screen.findByRole("button", { name: "+ New provider" }));

    const dialog = await screen.findByRole("dialog", { name: "New Provider" });
    expect(dialog.getAttribute("aria-modal")).toBe("true");
    fireEvent.click(within(dialog).getByRole("button", { name: "Close" }));
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
  });

  test("focus moves into the form, and Escape hands it back to the opener", async () => {
    renderPage(routedFetch({ providers: [provider("prov-1", "Alpha Forge")], repos: [] }));
    const opener = await screen.findByRole("button", { name: "+ New provider" });
    opener.focus();
    fireEvent.click(opener);

    const dialog = await screen.findByRole("dialog", { name: "New Provider" });
    expect(document.activeElement).toBe(screen.getByLabelText("Name"));

    fireEvent.keyDown(document.activeElement!, { key: "Escape" });
    expect(dialog.isConnected).toBe(false);
    await waitFor(() => expect(document.activeElement).toBe(opener));
  });

  test("types that fail to load say so, and Retry loads them", async () => {
    const fetchMock = routedFetch({ providers: [], repos: [] });
    const route = fetchMock.getMockImplementation()!;
    let failTypes = true;
    fetchMock.mockImplementation((url: string, init?: RequestInit) =>
      String(url).includes("/remoteproviders/types") && failTypes
        ? Promise.resolve(reply(503, { error: "catalog unavailable" }))
        : route(url, init),
    );
    renderPage(fetchMock);
    fireEvent.click(await screen.findByRole("button", { name: "+ New provider" }));

    await screen.findByText(/Couldn't load the provider types: catalog unavailable/);
    expect(screen.queryByRole("option", { name: "GitHub" })).toBeNull();

    failTypes = false;
    fireEvent.click(screen.getByRole("button", { name: "Retry" }));

    await screen.findByRole("option", { name: "GitHub" });
    expect(screen.queryByText(/Couldn't load the provider types/)).toBeNull();
  });

  test("after a save, focus returns to the provider's Edit button", async () => {
    renderPage(routedFetch({ providers: [provider("prov-1", "Alpha Forge")], repos: [] }));
    await screen.findByRole("region", { name: "Alpha Forge" });

    const edit = within(card("Alpha Forge")).getByRole("button", { name: "Edit" });
    edit.focus();
    fireEvent.click(edit);
    await screen.findByRole("dialog", { name: "Edit Provider" });
    fireEvent.click(screen.getByText("Update"));
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());

    const replacement = within(card("Alpha Forge")).getByRole("button", { name: "Edit" });
    expect(replacement).not.toBe(edit);
    expect(document.activeElement).toBe(replacement);
  });

  test("Tab and Shift+Tab stay inside the form", async () => {
    renderPage(routedFetch({ providers: [], repos: [] }));
    fireEvent.click(await screen.findByRole("button", { name: "+ New provider" }));
    const dialog = await screen.findByRole("dialog", { name: "New Provider" });
    const close = within(dialog).getByRole("button", { name: "Close" });
    const create = within(dialog).getByRole("button", { name: "Create" });

    create.focus();
    fireEvent.keyDown(create, { key: "Tab" });
    expect(document.activeElement).toBe(close);

    fireEvent.keyDown(close, { key: "Tab", shiftKey: true });
    expect(document.activeElement).toBe(create);
  });

  test("the form cannot be closed while a save is in flight", async () => {
    const fetchMock = routedFetch({ providers: [provider("prov-1", "Alpha Forge")], repos: [] });
    const route = fetchMock.getMockImplementation()!;
    const save = deferred<Response>();
    fetchMock.mockImplementation((url: string, init?: RequestInit) =>
      init?.method === "PUT" ? save.promise : route(url, init),
    );
    renderPage(fetchMock);
    await screen.findByRole("region", { name: "Alpha Forge" });

    fireEvent.click(within(card("Alpha Forge")).getByRole("button", { name: "Edit" }));
    const dialog = await screen.findByRole("dialog", { name: "Edit Provider" });
    fireEvent.click(within(dialog).getByRole("button", { name: "Update" }));
    await waitFor(() =>
      expect(
        (within(dialog).getByRole("button", { name: "Cancel" }) as HTMLButtonElement).disabled,
      ).toBe(true),
    );

    fireEvent.keyDown(dialog, { key: "Escape" });
    fireEvent.mouseDown(dialog.parentElement!);
    expect(dialog.isConnected).toBe(true);
    expect(
      (within(dialog).getByRole("button", { name: "Close" }) as HTMLButtonElement).disabled,
    ).toBe(true);

    save.resolve(reply(200, provider("prov-1", "Alpha Forge")));
    await waitFor(() => expect(dialog.isConnected).toBe(false));
  });

  test("an empty required field stops the save before any request", async () => {
    const fetchMock = routedFetch({ providers: [], repos: [] });
    renderPage(fetchMock);
    fireEvent.click(await screen.findByRole("button", { name: "+ New provider" }));
    await screen.findByRole("option", { name: "GitHub" });

    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "GitHub" } });
    fireEvent.change(screen.getByLabelText("Type"), { target: { value: "GitHub" } });
    fireEvent.click(screen.getByText("Create"));
    await new Promise((r) => setTimeout(r, 0));

    expect(
      fetchMock.mock.calls.some(
        ([, options]) => (options as RequestInit | undefined)?.method === "POST",
      ),
    ).toBe(false);
    expect(screen.getByRole("dialog", { name: "New Provider" })).toBeTruthy();
  });

  test("a refused save says why and keeps the form open", async () => {
    const fetchMock = routedFetch({ providers: [], repos: [] });
    const route = fetchMock.getMockImplementation()!;
    fetchMock.mockImplementation((url: string, init?: RequestInit) =>
      String(url).endsWith("/remoteproviders") && init?.method === "POST"
        ? Promise.resolve(reply(400, { error: "Unsupported remote provider type." }))
        : route(url, init),
    );
    renderPage(fetchMock);
    fireEvent.click(await screen.findByRole("button", { name: "+ New provider" }));
    await screen.findByRole("option", { name: "GitHub" });

    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "GitHub" } });
    fireEvent.change(screen.getByLabelText("Type"), { target: { value: "GitHub" } });
    fireEvent.change(screen.getByLabelText("Base URL"), {
      target: { value: "https://github.example" },
    });
    fireEvent.click(screen.getByText("Create"));

    await screen.findByText("Couldn't save the provider: Unsupported remote provider type.");
    expect(screen.getByRole("dialog", { name: "New Provider" })).toBeTruthy();
  });

  test("saving a provider keeps it the default", async () => {
    const fetchMock = routedFetch({
      providers: [provider("prov-1", "Alpha Forge", { isDefault: true })],
      repos: [],
    });
    renderPage(fetchMock);
    await screen.findByRole("region", { name: "Alpha Forge" });

    fireEvent.click(within(card("Alpha Forge")).getByRole("button", { name: "Edit" }));
    await screen.findByText("Edit Provider");
    fireEvent.click(screen.getByText("Update"));
    await waitFor(() => expect(screen.queryByText("Edit Provider")).toBeNull());

    const putCall = fetchMock.mock.calls.find(
      ([, options]) => (options as RequestInit | undefined)?.method === "PUT",
    );
    const putBody = (putCall?.[1] as RequestInit | undefined)?.body as string;
    expect(JSON.parse(putBody).isDefault).toBe(true);
  });

  test("a stored type in other casing is the catalog's type, listed once", async () => {
    renderPage(
      routedFetch({
        providers: [provider("prov-1", "Alpha Forge", { type: "github" })],
        repos: [],
      }),
    );
    await screen.findByRole("region", { name: "Alpha Forge" });

    fireEvent.click(within(card("Alpha Forge")).getByRole("button", { name: "Edit" }));
    await screen.findByRole("option", { name: "GitHub" });

    expect(screen.queryByRole("option", { name: "github" })).toBeNull();
    expect((screen.getByLabelText("Type") as HTMLSelectElement).value).toBe("GitHub");
  });

  test("with only repositories whose provider is missing, a provider can still be added", async () => {
    renderPage(routedFetch({ providers: [], repos: [repo("repo-1", "lost-app", "prov-gone")] }));

    await screen.findByRole("region", { name: "Provider not found" });
    fireEvent.click(screen.getByRole("button", { name: "+ New provider" }));
    expect(await screen.findByRole("dialog", { name: "New Provider" })).toBeTruthy();
  });
});

describe("Repositories page — provider Test button", () => {
  test("each card tests its own provider and shows the result in that card only", async () => {
    const state = {
      providers: [provider("prov-1", "Alpha Forge"), provider("prov-2", "Beta Forge")],
      repos: [],
    };
    const pending: Record<string, ReturnType<typeof deferred<Response>>> = {};
    const fetchMock = routedFetch(state, (id) => {
      pending[id] = deferred<Response>();
      return pending[id].promise;
    });
    renderPage(fetchMock);
    await waitFor(() => expect(screen.getByText("Alpha Forge")).toBeTruthy());

    fireEvent.click(within(card("Alpha Forge")).getByRole("button", { name: "Test" }));

    const running = await within(card("Alpha Forge")).findByRole("button", { name: "Testing…" });
    expect((running as HTMLButtonElement).disabled).toBe(true);
    expect(
      (within(card("Beta Forge")).getByRole("button", { name: "Test" }) as HTMLButtonElement)
        .disabled,
    ).toBe(false);
    expect(fetchMock).toHaveBeenCalledWith(
      expect.stringContaining("/remoteproviders/prov-1/test"),
      expect.objectContaining({ method: "POST" }),
    );

    pending["prov-1"].resolve(
      reply(200, { ok: true, outcome: "Ok", message: "Signed in as forge-bot.", detail: null }),
    );
    await within(card("Alpha Forge")).findByText("Signed in as forge-bot.");
    expect(card("Alpha Forge").querySelector("pre")).toBeNull();
    expect(within(card("Beta Forge")).queryByText("Signed in as forge-bot.")).toBeNull();

    fireEvent.click(within(card("Beta Forge")).getByRole("button", { name: "Test" }));
    pending["prov-2"].resolve(
      reply(200, {
        ok: false,
        outcome: "InvalidApiKey",
        message: "The API key was rejected.",
        detail: "HTTP 401: user does not exist",
      }),
    );

    await within(card("Beta Forge")).findByText("The API key was rejected.");
    const detail = within(card("Beta Forge")).getByText("HTTP 401: user does not exist");
    expect(detail.closest("pre")).not.toBeNull();
    expect(within(card("Alpha Forge")).getByText("Signed in as forge-bot.")).toBeTruthy();
  });

  test("a call to ILD that fails says the test couldn't run, with the error", async () => {
    const answers: Array<() => Promise<Response>> = [
      () => Promise.reject(new TypeError("Failed to fetch")),
      () => Promise.resolve(reply(500, { error: "boom" })),
    ];
    renderPage(
      routedFetch({ providers: [provider("prov-1", "Alpha Forge")], repos: [] }, () =>
        answers.shift()!(),
      ),
    );
    await waitFor(() => expect(screen.getByText("Alpha Forge")).toBeTruthy());

    fireEvent.click(within(card("Alpha Forge")).getByRole("button", { name: "Test" }));
    await within(card("Alpha Forge")).findByText("Couldn't run the test: Failed to fetch");

    fireEvent.click(within(card("Alpha Forge")).getByRole("button", { name: "Test" }));
    await within(card("Alpha Forge")).findByText("Couldn't run the test: boom");
    expect(within(card("Alpha Forge")).queryByText(/Failed to fetch/)).toBeNull();
  });

  test("saving a provider clears its result, and drops one still in flight", async () => {
    const pending: Array<ReturnType<typeof deferred<Response>>> = [];
    renderPage(
      routedFetch({ providers: [provider("prov-1", "Alpha Forge")], repos: [] }, () => {
        const d = deferred<Response>();
        pending.push(d);
        return d.promise;
      }),
    );
    await waitFor(() => expect(screen.getByText("Alpha Forge")).toBeTruthy());

    const save = async () => {
      fireEvent.click(within(card("Alpha Forge")).getByRole("button", { name: "Edit" }));
      await screen.findByText("Edit Provider");
      fireEvent.click(screen.getByText("Update"));
      await waitFor(() => expect(screen.queryByText("Edit Provider")).toBeNull());
    };

    fireEvent.click(within(card("Alpha Forge")).getByRole("button", { name: "Test" }));
    pending[0].resolve(
      reply(200, { ok: true, outcome: "Ok", message: "Signed in as forge-bot.", detail: null }),
    );
    await within(card("Alpha Forge")).findByText("Signed in as forge-bot.");

    await save();
    await waitFor(() => expect(screen.queryByText("Signed in as forge-bot.")).toBeNull());

    fireEvent.click(within(card("Alpha Forge")).getByRole("button", { name: "Test" }));
    await within(card("Alpha Forge")).findByRole("button", { name: "Testing…" });
    await save();
    await within(card("Alpha Forge")).findByRole("button", { name: "Test" });

    pending[1].resolve(
      reply(200, { ok: false, outcome: "Unreachable", message: "Stale answer.", detail: "old" }),
    );
    await pending[1].promise;
    await new Promise((r) => setTimeout(r, 0));
    expect(screen.queryByText("Stale answer.")).toBeNull();
  });

  test("saving a provider keeps its repositories' results", async () => {
    renderPage(
      routedFetch(
        {
          providers: [provider("prov-1", "Alpha Forge")],
          repos: [repo("repo-1", "alpha-app", "prov-1")],
        },
        undefined,
        () =>
          Promise.resolve(
            reply(200, { ok: true, outcome: "Ok", message: "Reached branch main.", detail: null }),
          ),
      ),
    );
    await waitFor(() => expect(screen.getByText("alpha-app")).toBeTruthy());

    fireEvent.click(within(repoRow("alpha-app")).getByRole("button", { name: "Test" }));
    await within(repoRow("alpha-app")).findByText("Reached branch main.");

    const providerEdit = within(card("Alpha Forge"))
      .getAllByRole("button", { name: "Edit" })
      .find((b) => !repoRow("alpha-app").contains(b))!;
    fireEvent.click(providerEdit);
    await screen.findByText("Edit Provider");
    fireEvent.click(screen.getByText("Update"));
    await waitFor(() => expect(screen.queryByText("Edit Provider")).toBeNull());

    expect(within(repoRow("alpha-app")).getByText("Reached branch main.")).toBeTruthy();
  });
});

describe("Repositories opened from the setup checklist", () => {
  test("?new=provider opens the new-provider dialog", async () => {
    renderPage(routedFetch({ providers: [], repos: [] }), "/repositories?new=provider");
    await screen.findByText("New Provider");
  });

  test("?new=repository opens the add-repository form when there is one provider", async () => {
    renderPage(
      routedFetch({ providers: [provider("prov-1", "Alpha Forge")], repos: [] }),
      "/repositories?new=repository",
    );
    await screen.findByText("New Repository");
  });

  test("?new=repository leaves the choice of provider to the user when there are several", async () => {
    renderPage(
      routedFetch({
        providers: [provider("prov-1", "Alpha Forge"), provider("prov-2", "Beta Forge")],
        repos: [],
      }),
      "/repositories?new=repository",
    );
    await screen.findByLabelText("Alpha Forge", { selector: "section" });
    expect(screen.queryByText("New Repository")).toBeNull();
  });
});
