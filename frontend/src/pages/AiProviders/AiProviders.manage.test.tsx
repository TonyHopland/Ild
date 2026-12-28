import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter } from "react-router";
import AiProviders from "./index";
import { reply, stubFetch } from "../../test-support";
import { makeAgent } from "../../test-fixtures/aiAgents";
import { aiAgentService } from "../../services/auth";
import type { AiProvider } from "../../types";

afterEach(() => {
  cleanup();
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

const provider = (id: string, name: string, type = "claude-code"): AiProvider => ({
  id,
  name,
  type,
  baseUrl: "",
  apiKey: "",
  settings: null,
  model: "",
  parallelism: 0,
  createdAt: "2026-01-01T00:00:00Z",
});

const opus = makeAgent({ id: "a-1", aiProviderId: "p-1", name: "Opus", isDefault: true });
const sonnet = makeAgent({ id: "a-2", aiProviderId: "p-1", name: "Sonnet" });

function serve(
  providers: ReturnType<typeof provider>[],
  refuseMove = false,
  agents = [opus, sonnet],
) {
  let moved = 0;
  return stubFetch(({ method, path }) => {
    const lower = path.toLowerCase();
    if (lower.endsWith("/agentadapters"))
      return reply(200, [{ type: "claude-code", displayName: "Claude Code", cliAuth: null }]);
    if (method === "GET" && lower.endsWith("/aiproviders")) return reply(200, providers);
    if (method === "GET" && lower.endsWith("/aiagents")) return reply(200, agents);
    if (lower.endsWith("/usage"))
      return reply(200, { uses: ["Schedules: Nightly"], notes: ["Overrides unchecked"] });
    if (lower.endsWith("/move/preview"))
      return reply(200, { changes: moved ? ["Base URL: a → b"] : [] });
    if (lower.endsWith("/move")) {
      if (refuseMove && moved++ === 0) return reply(409, { error: "Check it again." });
      return reply(200, sonnet);
    }
    return reply(204);
  });
}

async function renderPage() {
  render(
    <MemoryRouter>
      <AiProviders />
    </MemoryRouter>,
  );
  await screen.findByRole("group", { name: "Opus" });
}

/** The menu of "agent X" or "provider X", opened unless it already is. */
function menu(owner: string) {
  const name = `More actions for ${owner}`;
  if (!screen.queryByRole("menu", { name })) fireEvent.click(screen.getByRole("button", { name }));
  return within(screen.getByRole("menu", { name }));
}

const item = (owner: string, name: string) => menu(owner).getByRole("menuitem", { name });

/** Why the item cannot be chosen now, or null when it can. */
function reasonFor(owner: string, name: string) {
  const element = item(owner, name);
  if (element.getAttribute("aria-disabled") !== "true") return null;
  return document.getElementById(element.getAttribute("aria-describedby")!)!.textContent;
}

describe("AI Providers: moving and deleting", () => {
  test("every menu has the same items, and one that cannot be used says why", async () => {
    serve([provider("p-1", "Claude"), provider("p-2", "Codex", "codex")]);
    await renderPage();

    for (const row of ["Opus", "Sonnet"]) {
      expect(
        within(screen.getByRole("group", { name: row }))
          .getAllByRole("button")
          .map((b) => b.textContent),
      ).toEqual(["Edit", "Configure in CLI", ""]);
      expect(
        menu(`agent ${row}`)
          .getAllByRole("menuitem")
          .map((i) => i.firstChild!.textContent),
      ).toEqual(["Set as default", "Move", "Delete"]);
    }
    expect(reasonFor("agent Opus", "Set as default")).toBe("Already the default");
    expect(reasonFor("agent Opus", "Move")).toBe("No other Claude Code provider");
    expect(reasonFor("agent Opus", "Delete")).toBe("Set another default first");
    expect(reasonFor("agent Sonnet", "Set as default")).toBeNull();
    expect(reasonFor("agent Sonnet", "Delete")).toBeNull();
    expect(reasonFor("provider Claude", "Delete")).toBe("Move or delete its agents first");
    expect(reasonFor("provider Codex", "Delete")).toBeNull();
  });

  test("a move shows what changes, and shows it again when it is refused as out of date", async () => {
    const calls = serve([provider("p-1", "Claude"), provider("p-2", "Other")], true);
    await renderPage();

    fireEvent.click(item("agent Sonnet", "Move"));
    const dialog = screen.getByRole("dialog", { name: "Move agent" });
    await within(dialog).findByText("Nothing changes for this agent.");
    fireEvent.click(within(dialog).getByRole("button", { name: "Move" }));

    await within(dialog).findByText("Base URL: a → b");
    expect(within(dialog).getByRole("alert").textContent).toBe("Check it again.");
    fireEvent.click(within(dialog).getByRole("button", { name: "Move" }));
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
    expect(calls.filter((c) => c.path.endsWith("/move")).map((c) => c.body)).toEqual([
      { targetProviderId: "p-2", changes: [] },
      { targetProviderId: "p-2", changes: ["Base URL: a → b"] },
    ]);
  });

  test("deleting an agent says what uses it before it is deleted", async () => {
    const calls = serve([provider("p-1", "Claude")]);
    await renderPage();

    fireEvent.click(item("agent Sonnet", "Delete"));
    const dialog = await screen.findByRole("dialog", { name: "Delete agent" });
    await within(dialog).findByText("Schedules: Nightly");
    expect(dialog.textContent).toContain("Overrides unchecked");
    expect(calls.some((c) => c.method === "DELETE")).toBe(false);
    fireEvent.click(within(dialog).getByRole("button", { name: "Delete" }));

    await waitFor(() =>
      expect(calls.find((c) => c.method === "DELETE")?.path).toMatch(/\/aiagents\/a-2$/),
    );
  });

  test("an agent or provider a launch is using cannot be deleted, and says so", async () => {
    serve([provider("p-1", "Claude"), { ...provider("p-2", "Empty"), inUse: true }], false, [
      opus,
      { ...sonnet, inUse: true },
    ]);
    await renderPage();

    expect(reasonFor("agent Sonnet", "Delete")).toBe("A run or chat turn is using it");
    expect(reasonFor("provider Empty", "Delete")).toBe("A run or chat turn is using it");
  });

  test("Delete comes back once a run has ended, and the reading stops", async () => {
    vi.useFakeTimers();
    const providers = [provider("p-1", "Claude"), { ...provider("p-2", "Empty"), inUse: true }];
    const agents = [opus, { ...sonnet, inUse: true }];
    const calls = serve(providers, false, agents);
    const pass = (ms: number) => act(() => vi.advanceTimersByTimeAsync(ms));
    const reads = () => calls.filter((c) => c.method === "GET").length;
    render(
      <MemoryRouter>
        <AiProviders />
      </MemoryRouter>,
    );
    await pass(0);
    // Both menus stay open over the reads that follow.
    fireEvent.click(screen.getByRole("button", { name: "More actions for agent Sonnet" }));
    fireEvent.click(screen.getByRole("button", { name: "More actions for provider Empty" }));
    expect(reasonFor("agent Sonnet", "Delete")).not.toBeNull();
    expect(reasonFor("provider Empty", "Delete")).not.toBeNull();

    providers[1] = provider("p-2", "Empty");
    agents[1] = sonnet;
    await pass(5000);

    expect(reasonFor("agent Sonnet", "Delete")).toBeNull();
    expect(reasonFor("provider Empty", "Delete")).toBeNull();
    const after = reads();
    await pass(60_000);
    expect(reads()).toBe(after);
  });

  test("nothing is read again for a run whose Delete says something else", async () => {
    vi.useFakeTimers();
    const calls = serve([{ ...provider("p-1", "Claude"), inUse: true }], false, [
      { ...opus, inUse: true },
    ]);
    render(
      <MemoryRouter>
        <AiProviders />
      </MemoryRouter>,
    );
    await act(() => vi.advanceTimersByTimeAsync(0));
    const reads = calls.length;

    await act(() => vi.advanceTimersByTimeAsync(60_000));

    expect(calls.length).toBe(reads);
  });

  test("a background read changes nothing in an open move dialog", async () => {
    vi.useFakeTimers();
    const providers = [provider("p-1", "Claude"), provider("p-2", "Other")];
    serve(providers, false, [opus, { ...sonnet, inUse: true }]);
    render(
      <MemoryRouter>
        <AiProviders />
      </MemoryRouter>,
    );
    await act(() => vi.advanceTimersByTimeAsync(0));
    fireEvent.click(item("agent Sonnet", "Move"));
    await act(() => vi.advanceTimersByTimeAsync(0));

    providers.splice(1, 1);
    await act(() => vi.advanceTimersByTimeAsync(5000));

    const dialog = screen.getByRole("dialog", { name: "Move agent" });
    expect(screen.queryByRole("region", { name: "Other" })).toBeNull();
    expect((within(dialog).getByRole("combobox") as HTMLSelectElement).value).toBe("p-2");
  });

  test("an answer about what uses one agent never replaces the question about another", async () => {
    const usage = new Map<string, () => void>();
    const answer = vi
      .spyOn(aiAgentService, "getUsage")
      .mockImplementation(
        (id) =>
          new Promise((resolve) =>
            usage.set(id, () => resolve({ uses: [`Schedules: of ${id}`], notes: [] })),
          ),
      );
    serve([provider("p-1", "Claude")], false, [
      opus,
      sonnet,
      { ...sonnet, id: "a-3", name: "Haiku" },
    ]);
    await renderPage();

    fireEvent.click(item("agent Sonnet", "Delete"));
    const first = screen.getByRole("dialog", { name: "Delete agent" });
    expect(
      (within(first).getByRole("button", { name: "Delete" }) as HTMLButtonElement).disabled,
    ).toBe(true);
    fireEvent.click(within(first).getByRole("button", { name: "Cancel" }));
    fireEvent.click(item("agent Haiku", "Delete"));
    await act(async () => usage.get("a-3")!());
    await act(async () => usage.get("a-2")!());

    const dialog = screen.getByRole("dialog", { name: "Delete agent" });
    expect(dialog.textContent).toContain("Delete the agent Haiku?");
    expect(dialog.textContent).not.toContain("of a-2");
    answer.mockRestore();
  });

  test("a late answer for a provider no longer picked does not replace the current one", async () => {
    const previews = new Map<string, () => void>();
    const answer = vi
      .spyOn(aiAgentService, "previewMove")
      .mockImplementation(
        (_id, target) =>
          new Promise((resolve) =>
            previews.set(target, () => resolve({ changes: [`Base URL: a → ${target}`] })),
          ),
      );
    serve([provider("p-1", "Claude"), provider("p-2", "Second"), provider("p-3", "Third")]);
    await renderPage();

    fireEvent.click(item("agent Sonnet", "Move"));
    const dialog = screen.getByRole("dialog", { name: "Move agent" });
    const picker = within(dialog).getByRole("combobox");
    fireEvent.change(picker, { target: { value: "p-2" } });
    fireEvent.change(picker, { target: { value: "p-3" } });
    await act(async () => previews.get("p-3")!());
    await act(async () => previews.get("p-2")!());

    expect(dialog.textContent).toContain("Base URL: a → p-3");
    expect(
      (within(dialog).getByRole("button", { name: "Move" }) as HTMLButtonElement).disabled,
    ).toBe(false);
    answer.mockRestore();
  });

  test("deleting an empty provider says its token and network rules go", async () => {
    const calls = serve([provider("p-1", "Claude"), provider("p-2", "Empty")]);
    await renderPage();

    fireEvent.click(item("provider Empty", "Delete"));
    const dialog = screen.getByRole("dialog", { name: "Delete provider" });
    expect(dialog.textContent).toContain("stored token");
    expect(dialog.textContent).toContain("network rules are removed");
    fireEvent.click(within(dialog).getByRole("button", { name: "Delete" }));

    await waitFor(() =>
      expect(calls.find((c) => c.method === "DELETE")?.path).toContain("/aiproviders/p-2"),
    );
  });
});
