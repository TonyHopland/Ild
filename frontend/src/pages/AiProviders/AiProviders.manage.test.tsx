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

const button = (row: string, name: string) =>
  within(screen.getByRole("group", { name: row })).getByRole("button", {
    name,
  }) as HTMLButtonElement;

const reasonFor = (element: HTMLElement) =>
  document.getElementById(element.getAttribute("aria-describedby")!)?.textContent;

describe("AI Providers: moving and deleting", () => {
  test("every row has the same actions, and a disabled one says why", async () => {
    serve([provider("p-1", "Claude"), provider("p-2", "Codex", "codex")]);
    await renderPage();

    for (const row of ["Opus", "Sonnet"])
      expect(
        within(screen.getByRole("group", { name: row }))
          .getAllByRole("button")
          .map((b) => b.textContent),
      ).toEqual(["Set as default", "Edit", "Move", "Delete"]);
    expect(reasonFor(button("Opus", "Delete"))).toBe("Delete: choose another default first.");
    expect(reasonFor(button("Sonnet", "Move"))).toBe(
      "Move: there is no other Claude Code provider.",
    );
    expect(button("Sonnet", "Delete").disabled).toBe(false);
    const card = screen.getByRole("region", { name: "Claude" });
    const deleteProvider = within(card).getAllByRole("button", { name: "Delete" })[0];
    expect((deleteProvider as HTMLButtonElement).disabled).toBe(true);
    expect(reasonFor(deleteProvider)).toBe("Delete: move or delete its agents first.");
  });

  test("a move shows what changes, and shows it again when it is refused as out of date", async () => {
    const calls = serve([provider("p-1", "Claude"), provider("p-2", "Other")], true);
    await renderPage();

    fireEvent.click(button("Sonnet", "Move"));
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

  test("the move dialog stays while the move is under way", async () => {
    let finish = () => {};
    const answer = vi
      .spyOn(aiAgentService, "move")
      .mockImplementation(() => new Promise((resolve) => (finish = () => resolve(sonnet))));
    serve([provider("p-1", "Claude"), provider("p-2", "Other")]);
    await renderPage();

    fireEvent.click(button("Sonnet", "Move"));
    const dialog = screen.getByRole("dialog", { name: "Move agent" });
    await within(dialog).findByText("Nothing changes for this agent.");
    fireEvent.click(within(dialog).getByRole("button", { name: "Move" }));

    for (const name of ["Cancel", "Close"])
      expect((within(dialog).getByRole("button", { name }) as HTMLButtonElement).disabled).toBe(
        true,
      );
    fireEvent.mouseDown(dialog.parentElement!);
    expect(screen.queryByRole("dialog")).not.toBeNull();

    await act(async () => finish());
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
    answer.mockRestore();
  });

  test("deleting an agent says what uses it before it is deleted", async () => {
    const calls = serve([provider("p-1", "Claude")]);
    await renderPage();

    fireEvent.click(button("Sonnet", "Delete"));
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

    expect(reasonFor(button("Sonnet", "Delete"))).toBe("Delete: a run or chat turn is using it.");
    const card = screen.getByRole("region", { name: "Empty" });
    const deleteProvider = within(card).getByRole("button", { name: "Delete" });
    expect(reasonFor(deleteProvider)).toBe("Delete: a run or chat turn is still using it.");
  });

  test("Delete comes back once a run has ended, and the reading stops", async () => {
    vi.useFakeTimers();
    const providers = [provider("p-1", "Claude"), { ...provider("p-2", "Empty"), inUse: true }];
    const agents = [opus, { ...sonnet, inUse: true }];
    const calls = serve(providers, false, agents);
    const pass = (ms: number) => act(() => vi.advanceTimersByTimeAsync(ms));
    const reads = () => calls.filter((c) => c.method === "GET").length;
    const deleteProvider = () =>
      within(screen.getByRole("region", { name: "Empty" })).getByRole("button", {
        name: "Delete",
      }) as HTMLButtonElement;
    render(
      <MemoryRouter>
        <AiProviders />
      </MemoryRouter>,
    );
    await pass(0);
    expect(button("Sonnet", "Delete").disabled).toBe(true);
    expect(deleteProvider().disabled).toBe(true);

    providers[1] = provider("p-2", "Empty");
    agents[1] = sonnet;
    await pass(5000);

    expect(button("Sonnet", "Delete").disabled).toBe(false);
    expect(deleteProvider().disabled).toBe(false);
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
    fireEvent.click(button("Sonnet", "Move"));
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

    fireEvent.click(button("Sonnet", "Delete"));
    const first = screen.getByRole("dialog", { name: "Delete agent" });
    expect(
      (within(first).getByRole("button", { name: "Delete" }) as HTMLButtonElement).disabled,
    ).toBe(true);
    fireEvent.click(within(first).getByRole("button", { name: "Cancel" }));
    fireEvent.click(button("Haiku", "Delete"));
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

    fireEvent.click(button("Sonnet", "Move"));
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

    const card = screen.getByRole("region", { name: "Empty" });
    fireEvent.click(within(card).getByRole("button", { name: "Delete" }));
    const dialog = screen.getByRole("dialog", { name: "Delete provider" });
    expect(dialog.textContent).toContain("stored token");
    expect(dialog.textContent).toContain("network rules are removed");
    fireEvent.click(within(dialog).getByRole("button", { name: "Delete" }));

    await waitFor(() =>
      expect(calls.find((c) => c.method === "DELETE")?.path).toContain("/aiproviders/p-2"),
    );
  });
});
