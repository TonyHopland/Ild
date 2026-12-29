import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { render, screen, cleanup, within, waitFor } from "@testing-library/react";
import { MemoryRouter, Route, Routes, useLocation } from "react-router";
import Settings from "./index";
import { adminPageRedirects } from "../../utils/legacyRoutes";
import * as useAuthHook from "../../hooks/useAuth";
import * as signalRHook from "../../hooks/useSignalR";
import * as services from "../../services/auth";
import { WorkItemHubProvider } from "../../hooks/useWorkItemHub";

function renderAt(path: string) {
  vi.spyOn(useAuthHook, "useAuth").mockReturnValue({
    user: { id: "1", username: "testuser", createdAt: "2025-01-01" },
    token: "test-token",
    isAuthenticated: true,
    isLoading: false,
    login: vi.fn(),
    logout: vi.fn(),
  } as any);
  vi.spyOn(signalRHook, "useSignalR").mockReturnValue({
    connectionState: "connected",
    on: vi.fn(),
    off: vi.fn(),
    invoke: vi.fn(),
  } as any);

  return render(
    <MemoryRouter initialEntries={[path]}>
      <Routes>
        <Route path="/settings" element={<Settings />} />
        <Route path="/settings/:section" element={<Settings />} />
      </Routes>
    </MemoryRouter>,
    { wrapper: WorkItemHubProvider },
  );
}

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

describe("Settings sections", () => {
  test("brings the open section into view in a sideways menu", () => {
    vi.spyOn(Element.prototype, "getBoundingClientRect").mockImplementation(function (
      this: Element,
    ) {
      const open = this.getAttribute("aria-current") === "page";
      return { left: open ? 900 : 0, width: open ? 100 : 400 } as DOMRect;
    });
    const scrollLeft = vi.spyOn(Element.prototype, "scrollLeft", "set");

    renderAt("/settings/logging");

    expect(scrollLeft).toHaveBeenCalledWith(750);
  });

  test("links every section from the side menu", () => {
    renderAt("/settings");

    const nav = within(screen.getByRole("navigation", { name: /settings sections/i }));
    expect(nav.getAllByRole("link").map((l) => l.getAttribute("href"))).toEqual([
      "/settings/ild",
      "/settings/repositories",
      "/settings/ai-providers",
      "/settings/user",
      "/settings/network",
      "/settings/package-feeds",
      "/settings/agent-instructions",
      "/settings/tools",
      "/settings/logging",
      "/settings/global-variables",
      "/settings/work-item-server",
      "/settings/storage",
      "/settings/ai-access",
    ]);
  });

  test("opens on Ild when no section is named, and says so in the menu", () => {
    renderAt("/settings");

    expect(screen.getByRole("heading", { level: 2, name: "General" })).toBeTruthy();
    expect(screen.getByLabelText(/max concurrent/i)).toBeTruthy();
    // The URL names no section, so nothing but the page itself knows Ild is the
    // one on screen: what is highlighted has to be announced as current too.
    const nav = within(screen.getByRole("navigation", { name: /settings sections/i }));
    expect(nav.getByRole("link", { name: "General" }).getAttribute("aria-current")).toBe("page");
    expect(nav.getByRole("link", { name: "Logging" }).getAttribute("aria-current")).toBeNull();
  });

  test("shows the section named in the URL and marks it in the menu", () => {
    renderAt("/settings/logging");

    expect(screen.getByRole("heading", { level: 2, name: "Logging" })).toBeTruthy();
    const nav = within(screen.getByRole("navigation", { name: /settings sections/i }));
    expect(nav.getByRole("link", { name: "Logging" }).className).toContain("active");
    expect(nav.getByRole("link", { name: "Logging" }).getAttribute("aria-current")).toBe("page");
    expect(nav.getByRole("link", { name: "General" }).className).not.toContain("active");
    expect(nav.getByRole("link", { name: "General" }).getAttribute("aria-current")).toBeNull();
  });

  test("falls back to the first section for an unknown one", () => {
    renderAt("/settings/nonsense");

    expect(screen.getByRole("heading", { level: 2, name: "General" })).toBeTruthy();
    const nav = within(screen.getByRole("navigation", { name: /settings sections/i }));
    expect(nav.getByRole("link", { name: "General" }).getAttribute("aria-current")).toBe("page");
  });

  test.each([
    [
      "WorkItem Server",
      "work-item-server",
      () =>
        vi.spyOn(services.workItemServerService, "get").mockResolvedValue({
          url: null,
          hasApiKey: false,
          pollIntervalSeconds: 60,
          graceIntervalSeconds: 5,
        }),
      async () => {
        await screen.findByLabelText(/url/i);
      },
    ],
    [
      "Storage",
      "storage",
      () =>
        vi.spyOn(services.storageService, "getOverview").mockResolvedValue({
          categories: [],
          databases: [],
        }),
      async (loaded: ReturnType<typeof vi.spyOn>) => {
        await waitFor(() => expect(loaded).toHaveBeenCalled());
      },
    ],
  ] as const)(
    "shows the %s section at its own URL and marks only it current",
    async (name, path, mockService, loaded) => {
      const spy = mockService();
      renderAt(`/settings/${path}`);

      expect(screen.getByRole("heading", { level: 2, name })).toBeTruthy();
      const nav = within(screen.getByRole("navigation", { name: /settings sections/i }));
      const link = nav.getByRole("link", { name });
      expect(link.className).toContain("active");
      expect(
        nav.getAllByRole("link").filter((l) => l.getAttribute("aria-current") === "page"),
      ).toEqual([link]);
      await loaded(spy as never);
    },
  );
});

function Where() {
  const { pathname, search } = useLocation();
  return <div data-testid="where">{pathname + search}</div>;
}

describe("a crashing section", () => {
  test("keeps the Settings menu and shows the error inline, with Try again", async () => {
    vi.spyOn(console, "error").mockImplementation(() => {});
    // A reply the section cannot draw: it throws while rendering it.
    vi.spyOn(services.storageService, "getOverview").mockResolvedValue({
      categories: null,
      databases: null,
    } as never);
    renderAt("/settings/storage");

    const alert = await screen.findByRole("alert");
    expect(alert.textContent).toContain("Something went wrong");
    expect(screen.getByRole("button", { name: "Try again" })).toBeTruthy();
    const nav = within(screen.getByRole("navigation", { name: /settings sections/i }));
    expect(nav.getAllByRole("link").length).toBeGreaterThan(5);
  });
});

describe("the old admin page addresses", () => {
  test.each([
    ["/repositories", "/settings/repositories"],
    ["/remote-providers", "/settings/repositories"],
    ["/ai-providers", "/settings/ai-providers"],
    ["/global-variables", "/settings/global-variables"],
    ["/work-item-server", "/settings/work-item-server"],
  ])("redirects %s to its Settings section and keeps the query", (from, to) => {
    render(
      <MemoryRouter initialEntries={[`${from}?from=bookmark`]}>
        <Routes>
          {adminPageRedirects}
          <Route path="/settings/:section" element={<Where />} />
        </Routes>
      </MemoryRouter>,
    );
    expect(screen.getByTestId("where").textContent).toBe(`${to}?from=bookmark`);
  });
});

describe("the Repositories and AI Providers sections", () => {
  test("shows the Repositories section", async () => {
    vi.spyOn(services.repositoryService, "getEvery").mockResolvedValue([]);
    vi.spyOn(services.remoteProviderService, "getEvery").mockResolvedValue([]);
    vi.spyOn(services.packageFeedService, "list").mockResolvedValue([]);
    renderAt("/settings/repositories");
    await screen.findByText(/add a remote provider first/i);
    expect(screen.getByRole("heading", { level: 2, name: "Repositories" })).toBeTruthy();
  });

  test("shows the AI Providers section", async () => {
    vi.spyOn(services.aiProviderService, "getAll").mockResolvedValue([]);
    vi.spyOn(services.aiAgentService, "getAll").mockResolvedValue([]);
    vi.spyOn(services.agentAdapterService, "getAdapters").mockResolvedValue([]);
    renderAt("/settings/ai-providers");
    await screen.findByRole("button", { name: "+ New Provider" });
    expect(screen.getByRole("heading", { level: 2, name: "AI Providers" })).toBeTruthy();
  });
});

describe("an old Repositories link with a query", () => {
  test("keeps the query and the section opens the new-provider dialog", async () => {
    vi.spyOn(services.repositoryService, "getEvery").mockResolvedValue([]);
    vi.spyOn(services.remoteProviderService, "getEvery").mockResolvedValue([]);
    vi.spyOn(services.packageFeedService, "list").mockResolvedValue([]);
    vi.spyOn(useAuthHook, "useAuth").mockReturnValue({
      user: { id: "1", username: "testuser", createdAt: "2025-01-01" },
      token: "t",
      isAuthenticated: true,
      isLoading: false,
      login: vi.fn(),
      logout: vi.fn(),
    } as any);
    vi.spyOn(signalRHook, "useSignalR").mockReturnValue({
      connectionState: "connected",
      on: vi.fn(),
      off: vi.fn(),
      invoke: vi.fn(),
    } as any);

    function WhereWithSearch() {
      const { pathname, search, hash } = useLocation();
      return <div data-testid="at">{pathname + search + hash}</div>;
    }
    render(
      <MemoryRouter initialEntries={["/repositories?new=provider#top"]}>
        <Routes>
          {adminPageRedirects}
          <Route path="/settings/:section" element={<Settings />} />
        </Routes>
        <WhereWithSearch />
      </MemoryRouter>,
      { wrapper: WorkItemHubProvider },
    );

    expect(await screen.findByRole("dialog", { name: "New Provider" })).toBeTruthy();
    expect(screen.getByTestId("at").textContent).toContain(
      "/settings/repositories?new=provider#top",
    );
  });
});
