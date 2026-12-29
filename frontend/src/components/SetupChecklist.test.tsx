import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { MemoryRouter } from "react-router";
import SetupChecklist from "./SetupChecklist";
import * as authServices from "../services/auth";
import type { SetupStatus } from "../services/auth";

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

const FRESH: SetupStatus = {
  hasCodeHost: false,
  hasRepository: false,
  hasAiProvider: false,
  hasLoopTemplate: false,
  hasWorkItem: false,
  canRun: false,
  showChecklist: true,
};

function renderChecklist(status: SetupStatus, onChanged = vi.fn(), onCreate = vi.fn()) {
  render(
    <MemoryRouter>
      <SetupChecklist status={status} onCreateWorkItem={onCreate} onChanged={onChanged} />
    </MemoryRouter>,
  );
  return { onChanged, onCreate };
}

describe("SetupChecklist", () => {
  test("a fresh instance has no step done and the first work item locked", () => {
    renderChecklist(FRESH);
    expect(screen.getByText("0 of 4")).toBeTruthy();
    expect(screen.queryByText("(done)", { exact: false })).toBeNull();
    expect(
      (screen.getByRole("button", { name: "New work item" }) as HTMLButtonElement).disabled,
    ).toBe(true);
  });

  test("step 1 leads to a code host until one is connected, then to adding a repository", () => {
    renderChecklist(FRESH);
    expect(screen.getByRole("link", { name: "Connect a code host" }).getAttribute("href")).toBe(
      "/settings/repositories?new=provider",
    );
    expect(screen.queryByRole("link", { name: "Add a repository" })).toBeNull();
    cleanup();

    renderChecklist({ ...FRESH, hasCodeHost: true });
    expect(screen.getByRole("link", { name: "Add a repository" }).getAttribute("href")).toBe(
      "/settings/repositories?new=repository",
    );
    expect(screen.queryByRole("link", { name: "Connect a code host" })).toBeNull();
    expect(screen.getByRole("heading", { name: /Connect a code host.*\(to do\)/ })).toBeTruthy();
  });

  test("Add an AI provider leads to the open new-provider form", () => {
    renderChecklist(FRESH);
    expect(screen.getByRole("link", { name: "Add an AI provider" }).getAttribute("href")).toBe(
      "/settings/ai-providers?new=provider",
    );
  });

  test("the ticks and the count follow the status", () => {
    renderChecklist({
      ...FRESH,
      hasCodeHost: true,
      hasRepository: true,
      hasLoopTemplate: true,
    });
    expect(screen.getByText("2 of 4")).toBeTruthy();
    expect(screen.getByRole("heading", { name: /Connect a code host.*\(done\)/ })).toBeTruthy();
    expect(screen.getByRole("heading", { name: /Add an AI provider.*\(to do\)/ })).toBeTruthy();
    expect(screen.getByRole("heading", { name: /Pick a loop.*\(done\)/ })).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Import example loops" })).toBeNull();
  });

  test("the work item step ticks from the status and the count reaches 4 of 4", () => {
    renderChecklist({
      hasCodeHost: true,
      hasRepository: true,
      hasAiProvider: true,
      hasLoopTemplate: true,
      hasWorkItem: true,
      canRun: true,
      showChecklist: true,
    });
    expect(screen.getByText("4 of 4")).toBeTruthy();
    expect(
      screen.getByRole("heading", { name: /Create your first work item.*\(done\)/ }),
    ).toBeTruthy();
  });

  test("the first work item opens once steps 1 to 3 are done", () => {
    const { onCreate } = renderChecklist({
      hasCodeHost: true,
      hasRepository: true,
      hasAiProvider: true,
      hasLoopTemplate: true,
      hasWorkItem: false,
      canRun: true,
      showChecklist: true,
    });
    const button = screen.getByRole("button", { name: "New work item" }) as HTMLButtonElement;
    expect(button.disabled).toBe(false);
    fireEvent.click(button);
    expect(onCreate).toHaveBeenCalledOnce();
  });

  test("the example loops are imported in one click and the status is read again", async () => {
    const importLoops = vi
      .spyOn(authServices.setupService, "importExampleLoops")
      .mockResolvedValue(["Develop", "Prototype", "Ask", "Review"]);
    const { onChanged } = renderChecklist(FRESH);
    expect(screen.getByText("Develop")).toBeTruthy();
    expect(screen.getByText("Prototype")).toBeTruthy();
    expect(screen.getByText("Ask")).toBeTruthy();
    expect(screen.getByText("Review")).toBeTruthy();

    fireEvent.click(screen.getByRole("button", { name: "Import example loops" }));

    await waitFor(() => expect(onChanged).toHaveBeenCalled());
    expect(importLoops).toHaveBeenCalledOnce();
  });

  test("a failed import says so and reads nothing again", async () => {
    vi.spyOn(authServices.setupService, "importExampleLoops").mockRejectedValue(new Error("boom"));
    const { onChanged } = renderChecklist(FRESH);

    fireEvent.click(screen.getByRole("button", { name: "Import example loops" }));

    expect((await screen.findByRole("alert")).textContent).toContain("boom");
    expect(onChanged).not.toHaveBeenCalled();
  });

  test("dismissing calls the server and reads the status again", async () => {
    const dismiss = vi.spyOn(authServices.setupService, "dismiss").mockResolvedValue();
    const { onChanged } = renderChecklist(FRESH);

    fireEvent.click(screen.getByRole("button", { name: "Dismiss — I know what I'm doing" }));

    await waitFor(() => expect(onChanged).toHaveBeenCalled());
    expect(dismiss).toHaveBeenCalledOnce();
  });
});
