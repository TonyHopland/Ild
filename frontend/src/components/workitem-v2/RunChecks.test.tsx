import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { act, cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { CheckWarnings, RunChecksSection } from "./RunChecks";
import { loopRunService } from "../../services/auth";
import type { RunCheckExecution, RunChecksView } from "../../types";

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

function execution(overrides: Partial<RunCheckExecution> = {}): RunCheckExecution {
  return {
    id: "exec-1",
    check: "unit",
    treeHash: "0123456789abcdef0123456789abcdef01234567",
    attempt: 1,
    state: "passed",
    error: null,
    supersededById: null,
    startedAt: "2025-01-01T00:00:00Z",
    endedAt: "2025-01-01T00:01:05Z",
    durationSeconds: 65,
    ...overrides,
  };
}

function view(overrides: Partial<RunChecksView> = {}): RunChecksView {
  return { executions: [], currentError: null, warnings: [], ...overrides };
}

describe("the run's Checks section", () => {
  test("lists each execution with its check, tree, attempt, state and duration", async () => {
    vi.spyOn(loopRunService, "getChecks").mockResolvedValue(
      view({
        executions: [
          execution(),
          execution({
            id: "exec-2",
            check: "lint",
            attempt: 2,
            state: "failed",
            durationSeconds: 7,
          }),
        ],
      }),
    );

    render(<RunChecksSection runId="run-1" progress="a" />);
    fireEvent.click(await screen.findByRole("button", { name: /Checks \(2\)/ }));

    expect(screen.getByText("unit")).toBeTruthy();
    expect(screen.getByText("passed")).toBeTruthy();
    expect(screen.getByText("attempt 1")).toBeTruthy();
    expect(screen.getAllByText("0123456789ab")).toHaveLength(2);
    expect(screen.getByText("1m 5s")).toBeTruthy();
    expect(screen.getByText("lint")).toBeTruthy();
    expect(screen.getByText("failed")).toBeTruthy();
    expect(screen.getByText("attempt 2")).toBeTruthy();
    expect(screen.getByText("7s")).toBeTruthy();
  });

  test("shows the log of an execution when asked, and hides it again", async () => {
    vi.spyOn(loopRunService, "getChecks").mockResolvedValue(view({ executions: [execution()] }));
    const getLog = vi
      .spyOn(loopRunService, "getCheckLog")
      .mockResolvedValue({ text: "3 tests passed" });

    render(<RunChecksSection runId="run-1" progress="a" />);
    fireEvent.click(await screen.findByRole("button", { name: /Checks \(1\)/ }));
    fireEvent.click(screen.getByRole("button", { name: "Show log of unit attempt 1" }));

    expect(await screen.findByText("3 tests passed")).toBeTruthy();
    expect(getLog).toHaveBeenCalledWith("run-1", "exec-1");

    fireEvent.click(screen.getByRole("button", { name: "Hide log of unit attempt 1" }));
    expect(screen.queryByText("3 tests passed")).toBeNull();
  });

  test("says so when a log cannot be read", async () => {
    vi.spyOn(loopRunService, "getChecks").mockResolvedValue(view({ executions: [execution()] }));
    vi.spyOn(loopRunService, "getCheckLog").mockRejectedValue({
      status: 404,
      message: "Not Found",
    });

    render(<RunChecksSection runId="run-1" progress="a" />);
    fireEvent.click(await screen.findByRole("button", { name: /Checks \(1\)/ }));
    fireEvent.click(screen.getByRole("button", { name: "Show log of unit attempt 1" }));

    expect(await screen.findByText("Not Found")).toBeTruthy();
  });

  test("shows why a check could not be run", async () => {
    vi.spyOn(loopRunService, "getChecks").mockResolvedValue(
      view({
        executions: [execution({ state: "error", error: "The working directory is missing." })],
      }),
    );

    render(<RunChecksSection runId="run-1" progress="a" />);
    fireEvent.click(await screen.findByRole("button", { name: /Checks \(1\)/ }));

    expect(screen.getByText("The working directory is missing.")).toBeTruthy();
  });

  test("lists the warnings at the current tree above the executions", async () => {
    vi.spyOn(loopRunService, "getChecks").mockResolvedValue(
      view({
        executions: [execution()],
        warnings: [
          { check: "unit", text: "flaky tests: Calc.Rounds (failed 1/5)" },
          { check: "unit", text: "definition changed in this branch" },
        ],
      }),
    );

    render(<RunChecksSection runId="run-1" progress="a" />);
    fireEvent.click(await screen.findByRole("button", { name: /Checks \(1\)/ }));

    const warnings = screen.getByRole("alert", { name: "Check warnings" });
    expect(warnings.textContent).toContain("flaky tests: Calc.Rounds (failed 1/5)");
    expect(warnings.textContent).toContain("definition changed in this branch");
  });

  test("counts an execution passed over for a stored result once, under the one that holds it", async () => {
    vi.spyOn(loopRunService, "getChecks").mockResolvedValue(
      view({
        executions: [
          execution(),
          execution({ id: "exec-2", state: "cancelled", supersededById: "exec-1" }),
        ],
      }),
    );

    render(<RunChecksSection runId="run-1" progress="a" />);

    expect(await screen.findByRole("button", { name: /Checks \(1\)/ })).toBeTruthy();
  });

  test("shows nothing for a run that ran no checks", async () => {
    const getChecks = vi.spyOn(loopRunService, "getChecks").mockResolvedValue(view());

    const { container } = render(<RunChecksSection runId="run-1" progress="a" />);
    await waitFor(() => expect(getChecks).toHaveBeenCalled());
    await act(async () => {});

    expect(container.textContent).toBe("");
  });

  test("says so when the checks cannot be read, rather than showing nothing", async () => {
    vi.spyOn(loopRunService, "getChecks").mockRejectedValue({ status: 500, message: "boom" });

    render(<RunChecksSection runId="run-1" progress="a" />);

    expect(await screen.findByText(/Checks could not be read: boom/)).toBeTruthy();
  });

  test("reads again when the run has moved on, so a check that finished shows", async () => {
    const getChecks = vi
      .spyOn(loopRunService, "getChecks")
      .mockResolvedValueOnce(
        view({ executions: [execution({ state: "running", durationSeconds: null })] }),
      )
      .mockResolvedValue(view({ executions: [execution()] }));

    const { rerender } = render(<RunChecksSection runId="run-1" progress="a" />);
    fireEvent.click(await screen.findByRole("button", { name: /Checks \(1\)/ }));
    expect(screen.getByText("running")).toBeTruthy();

    rerender(<RunChecksSection runId="run-1" progress="b" />);

    expect(await screen.findByText("passed")).toBeTruthy();
    expect(getChecks).toHaveBeenCalledTimes(2);
  });
});

describe("the warnings shown at an approval", () => {
  test("name each check and what is wrong with it", async () => {
    vi.spyOn(loopRunService, "getChecks").mockResolvedValue(
      view({ warnings: [{ check: "e2e", text: "definition changed in this branch" }] }),
    );

    render(<CheckWarnings runId="run-1" />);

    const warnings = await screen.findByRole("alert", { name: "Check warnings" });
    expect(warnings.textContent).toContain("e2e: definition changed in this branch");
  });

  test("say so when the checks could not be read, rather than showing nothing", async () => {
    vi.spyOn(loopRunService, "getChecks").mockRejectedValue({ status: 500, message: "boom" });

    render(<CheckWarnings runId="run-1" />);

    expect((await screen.findByRole("alert", { name: "Check warnings" })).textContent).toContain(
      "boom",
    );
  });

  test("say so when the current tree could not be compared", async () => {
    vi.spyOn(loopRunService, "getChecks").mockResolvedValue(
      view({ currentError: "The base branch is not known to the worktree." }),
    );

    render(<CheckWarnings runId="run-1" />);

    expect((await screen.findByRole("alert", { name: "Check warnings" })).textContent).toContain(
      "The base branch is not known",
    );
  });

  test("are not there when there is nothing to warn about", async () => {
    const getChecks = vi.spyOn(loopRunService, "getChecks").mockResolvedValue(view());

    const { container } = render(<CheckWarnings runId="run-1" />);

    await waitFor(() => expect(getChecks).toHaveBeenCalled());
    await act(async () => {});
    expect(container.textContent).toBe("");
  });
});
