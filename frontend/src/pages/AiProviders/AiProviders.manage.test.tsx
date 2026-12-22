import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter } from "react-router";
import AiProviders from "./index";
import { reply, stubFetch } from "../../test-support";
import { makeAgent } from "../../test-fixtures/aiAgents";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const provider = (id: string, name: string, type = "claude-code") => ({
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

function serve(providers: ReturnType<typeof provider>[], refuseMove = false) {
  let moved = 0;
  return stubFetch(({ method, path }) => {
    const lower = path.toLowerCase();
    if (lower.endsWith("/agentadapters"))
      return reply(200, [{ type: "claude-code", displayName: "Claude Code", cliAuth: null }]);
    if (method === "GET" && lower.endsWith("/aiproviders")) return reply(200, providers);
    if (method === "GET" && lower.endsWith("/aiagents")) return reply(200, [opus, sonnet]);
    if (lower.endsWith("/usage")) return reply(200, { uses: ["Schedules: Nightly"] });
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

  test("deleting an agent says what uses it before it is deleted", async () => {
    const calls = serve([provider("p-1", "Claude")]);
    await renderPage();

    fireEvent.click(button("Sonnet", "Delete"));
    const dialog = await screen.findByRole("dialog", { name: "Delete agent" });
    expect(dialog.textContent).toContain("Schedules: Nightly");
    expect(calls.some((c) => c.method === "DELETE")).toBe(false);
    fireEvent.click(within(dialog).getByRole("button", { name: "Delete" }));

    await waitFor(() => expect(calls.some((c) => c.method === "DELETE")).toBe(true));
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
