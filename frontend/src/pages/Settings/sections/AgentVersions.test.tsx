import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter } from "react-router";
import AgentVersions from "./AgentVersions";
import { reply as respond, stubFetch } from "../../../test-support";
import type { ManagedAgentStatus, StoreInventoryItem } from "../../../types";

afterEach(() => {
  cleanup();
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

const agent = (over: Partial<ManagedAgentStatus> = {}): ManagedAgentStatus => ({
  key: "pi",
  displayName: "Pi",
  npmPackage: "@earendil-works/pi-coding-agent",
  installedVersion: "0.80.1",
  latestVersion: "0.80.2",
  updateAvailable: true,
  error: null,
  previousVersion: null,
  heldVersion: null,
  autoInstallVersion: null,
  autoInstallAfter: null,
  installing: false,
  installError: null,
  ...over,
});
const current = (over: Partial<ManagedAgentStatus> = {}) =>
  agent({ installedVersion: "0.80.2", updateAvailable: false, ...over });

interface Served {
  agents: ManagedAgentStatus[];
  act: (key: string, kind: "update" | "rollback") => Response | Promise<Response>;
  read?: () => Response | Promise<Response>;
}

/** A server answering with `served` as it is at each request. */
function serve(init: Partial<Served>) {
  const served: Served = { agents: [], act: () => respond(404), ...init };
  const calls = stubFetch(({ method, path }) => {
    const action = /\/managedagents\/([^/]+)\/(update|rollback)$/.exec(path);
    if (method === "POST" && action) return served.act(action[1], action[2] as "update");
    return served.read?.() ?? respond(200, served.agents);
  });
  const reads = () => calls.filter((c) => c.method === "GET").length;
  const posts = () => calls.filter((c) => c.method === "POST");
  return { served, reads, posts };
}

function deferred() {
  let resolve: (response: Response) => void = () => {};
  const promise = new Promise<Response>((done) => (resolve = done));
  return { promise, resolve: (body: unknown, status = 200) => resolve(respond(status, body)) };
}

const view = (stored: StoreInventoryItem[] = [], settled = true, path = "/settings/tools") => (
  <MemoryRouter initialEntries={[path]}>
    <AgentVersions stored={stored} settled={settled} />
  </MemoryRouter>
);

async function renderAgents(stored?: StoreInventoryItem[]) {
  render(view(stored));
  await waitFor(() => expect(screen.queryByText("Loading…")).toBeNull());
}

const row = (name: string) =>
  within(screen.getByText(name, { selector: ".tool-name" }).closest(".agent-item") as HTMLElement);
const button = (name: string | RegExp) => screen.getByRole("button", { name }) as HTMLButtonElement;

async function confirmRollback() {
  fireEvent.click(button("Roll back to 0.80.1"));
  fireEvent.click(
    within(await screen.findByRole("dialog", { name: "Roll back Pi?" })).getByRole("button", {
      name: "Roll back",
    }),
  );
}

describe("the agent versions", () => {
  test("shows each status: up to date, cooldown pending, held and not installed", async () => {
    const future = new Date(Date.now() + 3 * 24 * 3600 * 1000).toISOString();
    const past = new Date(Date.now() - 3600 * 1000).toISOString();
    serve({
      agents: [
        current(),
        current({
          key: "opencode",
          displayName: "OpenCode",
          autoInstallVersion: "1.2.0",
          autoInstallAfter: future,
        }),
        current({
          key: "codex",
          displayName: "Codex",
          autoInstallVersion: "1.3.0",
          autoInstallAfter: past,
        }),
        current({
          key: "claude-code",
          displayName: "Claude Code",
          installedVersion: "1.0.0",
          heldVersion: "1.1.0",
        }),
        agent({
          key: "extra",
          displayName: "Extra",
          installedVersion: null,
          latestVersion: null,
          updateAvailable: false,
        }),
      ],
    });
    await renderAgents();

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
    expect((row("Extra").getByRole("button") as HTMLButtonElement).disabled).toBe(true);
    expect(row("Extra").getByRole("button").textContent).toBe("Unavailable");
  });

  test("offers Update or Install only for a newer version and Roll back only with a previous one", async () => {
    serve({
      agents: [
        agent({ previousVersion: "0.80.0" }),
        current({ key: "opencode", displayName: "OpenCode" }),
        agent({ key: "codex", displayName: "Codex", installedVersion: null }),
      ],
    });
    await renderAgents();

    expect(row("Pi").getByText("v0.80.1")).toBeTruthy();
    expect(row("Pi").getByText("0.80.2 is available")).toBeTruthy();
    expect(row("Pi").getByRole("button", { name: "Update to 0.80.2" })).toBeTruthy();
    expect(row("Pi").getByRole("button", { name: "Roll back to 0.80.0" })).toBeTruthy();
    expect(row("OpenCode").queryByRole("button")).toBeNull();
    expect(row("Codex").getByRole("button", { name: "Install 0.80.2" })).toBeTruthy();
  });

  test("lists what the store holds under its agent, and the rest after the agents", async () => {
    const read = deferred();
    serve({ read: () => read.promise });
    const item = (name: string, version: string): StoreInventoryItem => ({
      name,
      version,
      repository: null,
      bytes: 1024,
      askedAt: null,
      replaced: false,
      removedAt: null,
      cleanUpFrom: null,
    });
    render(view([item("Pi", "0.79.0"), item("Node (runs the agents)", "24.0.0")]));

    expect(screen.getByText("Pi", { selector: ".tool-name" })).toBeTruthy();
    await act(async () => read.resolve([agent()]));

    expect(
      within(screen.getByRole("list", { name: "Pi in the toolchain store" })).getByText("0.79.0"),
    ).toBeTruthy();
    const entries = [...screen.getByRole("list", { name: "Agents" }).children];
    expect(entries.map((entry) => entry.querySelector(".tool-name")?.textContent)).toEqual([
      "Pi",
      "Node (runs the agents)",
    ]);
  });

  test("Roll back asks first, does nothing when cancelled, and rolls back when confirmed", async () => {
    const { posts } = serve({
      agents: [current({ previousVersion: "0.80.1" })],
      act: () => respond(200, current({ installedVersion: "0.80.1" })),
    });
    await renderAgents();

    fireEvent.click(button("Roll back to 0.80.1"));
    const dialog = await screen.findByRole("dialog", { name: "Roll back Pi?" });
    expect(dialog.textContent).toMatch(/even while in use/);
    fireEvent.click(within(dialog).getByRole("button", { name: "Cancel" }));
    expect(posts()).toHaveLength(0);

    await confirmRollback();

    await waitFor(() => expect(screen.queryByRole("button", { name: /Roll back to/ })).toBeNull());
    expect(posts()[0].path).toMatch(/\/managedagents\/pi\/rollback$/);
    expect(posts()[0].body).toEqual({ previousVersion: "0.80.1" });
  });

  test("a failed rollback shows its reason on the row and keeps the action", async () => {
    serve({
      agents: [current({ previousVersion: "0.80.1" })],
      act: () => respond(409, { error: "Pi has no previous version to roll back to." }),
    });
    await renderAgents();

    await confirmRollback();

    await screen.findByText("Pi has no previous version to roll back to.");
    expect(button("Roll back to 0.80.1").disabled).toBe(false);
  });

  test("a rollback the server refuses reloads the list, so a stale Roll back is not offered again", async () => {
    const { served } = serve({
      agents: [current({ previousVersion: "0.80.1" })],
      act: () => {
        served.agents = [current()];
        return respond(409, { error: "Reload and try again." });
      },
    });
    await renderAgents();

    await confirmRollback();

    await screen.findByText("Reload and try again.");
    await waitFor(() => expect(screen.queryByRole("button", { name: /Roll back to/ })).toBeNull());
  });

  test("claims nothing about being up to date when the latest version could not be read", async () => {
    serve({
      agents: [current({ latestVersion: null, error: "Could not reach the npm registry." })],
    });
    await renderAgents();

    expect(screen.getByText("Could not reach the npm registry.")).toBeTruthy();
    expect(screen.queryByText("Up to date")).toBeNull();
  });

  test("Update lifts a hold: the row comes back without it", async () => {
    const { posts } = serve({
      agents: [agent({ heldVersion: "0.80.2" })],
      act: () => respond(200, current()),
    });
    await renderAgents();
    expect(screen.getByText(/Held at 0.80.1 after rollback/)).toBeTruthy();

    fireEvent.click(button("Update to 0.80.2"));

    await screen.findByText("Up to date");
    expect(screen.queryByText(/Held at/)).toBeNull();
    expect(posts()[0].path).toMatch(/\/managedagents\/pi\/update$/);
    expect(posts()[0].body).toEqual({});
  });

  test("a later read neither changes the row of a running action nor overwrites its result", async () => {
    const update = deferred();
    let reread = deferred();
    const { served, reads } = serve({
      agents: [agent(), agent({ key: "opencode", displayName: "OpenCode" })],
      act: (key) => (key === "pi" ? update.promise : respond(502, { error: "down" })),
    });
    await renderAgents();
    fireEvent.click(row("Pi").getByRole("button"));
    served.read = () => reread.promise;
    const opencodeAt = (version: string) =>
      agent({ key: "opencode", displayName: "OpenCode", installedVersion: version });

    // A failed action on another agent reads the list again, here while Pi's still runs.
    fireEvent.click(row("OpenCode").getByRole("button"));
    await waitFor(() => expect(reads()).toBe(2));
    await act(async () => reread.resolve([current(), opencodeAt("0.80.0")]));

    expect(row("OpenCode").getByText("v0.80.0")).toBeTruthy();
    expect(row("Pi").getByText("v0.80.1")).toBeTruthy();
    expect(row("Pi").getByRole("button").textContent).toBe("Updating…");

    // And here the read began before Pi's action finished and ends after it.
    reread = deferred();
    fireEvent.click(row("OpenCode").getByRole("button"));
    await waitFor(() => expect(reads()).toBe(3));
    await act(async () => update.resolve(current()));
    await act(async () => reread.resolve([agent(), opencodeAt("0.79.0")]));

    expect(row("Pi").getByText("v0.80.2")).toBeTruthy();
    expect(row("OpenCode").getByText("v0.79.0")).toBeTruthy();
  });

  test("drops an update's error once a later read shows it got through", async () => {
    vi.useFakeTimers();
    const { served } = serve({
      agents: [agent()],
      act: () => {
        served.agents = [agent({ installing: true })];
        return respond(504, { error: "Gateway timeout" });
      },
    });
    render(view());
    await act(() => vi.advanceTimersByTimeAsync(0));
    fireEvent.click(button("Update to 0.80.2"));
    await act(() => vi.advanceTimersByTimeAsync(0));

    served.agents = [current()];
    await act(() => vi.advanceTimersByTimeAsync(3000));

    expect(screen.getByText("Up to date")).toBeTruthy();
    expect(screen.queryByText("Gateway timeout")).toBeNull();
  });

  test("follows an install the server runs, and offers Install again when it failed", async () => {
    vi.useFakeTimers();
    const missing = { installedVersion: null, latestVersion: null, updateAvailable: false };
    const { served, reads } = serve({ agents: [agent({ ...missing, installing: true })] });
    render(view());
    await act(() => vi.advanceTimersByTimeAsync(0));
    expect(button("Installing…").disabled).toBe(true);

    served.agents = [agent({ installedVersion: null, installError: "npm install failed" })];
    await act(() => vi.advanceTimersByTimeAsync(3000));

    expect(screen.getByText("npm install failed")).toBeTruthy();
    expect(button("Install 0.80.2").disabled).toBe(false);
    await act(() => vi.advanceTimersByTimeAsync(10_000));
    expect(reads()).toBe(2);
  });

  test("scrolls to the agents for a link to them, once the page above has its height", async () => {
    const scrolled = vi.fn();
    Element.prototype.scrollIntoView = scrolled;
    serve({});
    const path = "/settings/tools#agents";
    const { rerender } = render(view([], false, path));
    expect(scrolled).not.toHaveBeenCalled();

    rerender(view([], true, path));

    expect(scrolled).toHaveBeenCalledOnce();
    // And again when the agents arrive and the card has its height.
    await waitFor(() => expect(scrolled).toHaveBeenCalledTimes(2));
    delete (Element.prototype as Partial<Element>).scrollIntoView;
  });

  test("does not scroll back once the person has moved on", async () => {
    const scrolled = vi.fn();
    Element.prototype.scrollIntoView = scrolled;
    const read = deferred();
    serve({ read: () => read.promise });
    render(view([], true, "/settings/tools#agents"));

    fireEvent.wheel(window);
    await act(async () => read.resolve([agent()]));

    expect(scrolled).toHaveBeenCalledOnce();
    delete (Element.prototype as Partial<Element>).scrollIntoView;
  });
});

describe("updating several coding agents at once", () => {
  const pi = agent();
  const opencode = agent({
    key: "opencode",
    displayName: "OpenCode",
    installedVersion: "1.17.8",
    latestVersion: "1.17.9",
  });
  const codex = agent({
    key: "codex",
    displayName: "Codex",
    installedVersion: null,
    latestVersion: "0.162.1",
  });
  const done = (a: ManagedAgentStatus) => ({
    ...a,
    installedVersion: a.latestVersion,
    updateAvailable: false,
  });

  /** Every agent's update request stays open until the test settles it. */
  function deferredUpdates() {
    const pending = new Map<string, ReturnType<typeof deferred>>();
    const { posts } = serve({
      agents: [pi, opencode, codex],
      act: (key) => {
        pending.set(key, deferred());
        return pending.get(key)!.promise;
      },
    });
    const settle = async (key: string, status: number, body: unknown) => {
      await act(async () => pending.get(key)!.resolve(body, status));
    };
    return { settle, posts };
  }

  const action = (name: string) => row(name).getByRole("button") as HTMLButtonElement;

  function expectBusy(name: string, label: string) {
    expect(action(name).textContent).toBe(label);
    expect(action(name).disabled).toBe(true);
  }

  test("each clicked agent stays busy until its own request settles, and a failure shows on its row only", async () => {
    const { settle, posts } = deferredUpdates();
    await renderAgents();

    fireEvent.click(action("Pi"));
    fireEvent.click(action("OpenCode"));
    fireEvent.click(action("Codex"));
    expect(posts().map((call) => call.path.split("/").slice(-3).join("/"))).toEqual([
      "managedagents/pi/update",
      "managedagents/opencode/update",
      "managedagents/codex/update",
    ]);

    expectBusy("Pi", "Updating…");
    expectBusy("OpenCode", "Updating…");
    expectBusy("Codex", "Installing…");

    await settle("pi", 200, done(pi));

    expect(row("Pi").getByText("Up to date")).toBeTruthy();
    expectBusy("OpenCode", "Updating…");
    expectBusy("Codex", "Installing…");

    await settle("opencode", 502, { error: "npm install failed" });

    expect(row("OpenCode").getByText("npm install failed")).toBeTruthy();
    expect(action("OpenCode").textContent).toBe("Update to 1.17.9");
    expect(action("OpenCode").disabled).toBe(false);
    expectBusy("Codex", "Installing…");
    expect(row("Pi").queryByText("npm install failed")).toBeNull();
    expect(row("Codex").queryByText("npm install failed")).toBeNull();

    await settle("codex", 200, done(codex));

    expect(row("Codex").getByText("Up to date")).toBeTruthy();
    expect(row("OpenCode").getByText("npm install failed")).toBeTruthy();
  });

  test("an agent's own retry clears its error without touching another agent's", async () => {
    const { settle } = deferredUpdates();
    await renderAgents();

    fireEvent.click(action("Pi"));
    fireEvent.click(action("OpenCode"));
    await settle("pi", 502, { error: "pi registry down" });
    await settle("opencode", 502, { error: "opencode registry down" });

    fireEvent.click(action("Pi"));

    expectBusy("Pi", "Updating…");
    expect(row("Pi").queryByText("pi registry down")).toBeNull();
    expect(row("OpenCode").getByText("opencode registry down")).toBeTruthy();
    expect(action("OpenCode").disabled).toBe(false);
  });
});
