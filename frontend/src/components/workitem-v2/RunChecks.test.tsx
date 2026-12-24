import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { act, cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import {
  CHECKS_POLL_MS,
  CheckRunCard,
  CheckWarnings,
  RunChecksSection,
  useRunChecks,
} from "./RunChecks";
import { loopRunService } from "../../services/auth";
import type {
  RunCheckExecution,
  RunCheckLogPage,
  RunCheckRequest,
  RunChecksView,
} from "../../types";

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
    exitCode: 0,
    reportError: null,
    testCounts: null,
    failedTests: [],
    attempts: null,
    attemptCount: 0,
    flakyTests: [],
    warnings: [],
    lineCount: null,
    lastLine: null,
    ...overrides,
  };
}

function view(overrides: Partial<RunChecksView> = {}): RunChecksView {
  return {
    executions: [],
    requests: [],
    currentError: null,
    warnings: [],
    definitionWarnings: [],
    ...overrides,
  };
}

function logPage(text: string, overrides: Partial<RunCheckLogPage> = {}): RunCheckLogPage {
  return { totalLines: 1, firstLine: 1, lastLine: 1, hasMore: false, text, ...overrides };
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
    fireEvent.click(await screen.findByRole("button", { name: /Checks \(2 run/ }));

    const rows = [...document.querySelectorAll(".wiv2-run-entry-head")].map((r) => r.textContent);
    expect(rows).toEqual([
      "unitpassedattempt 1 · tree 0123456789ab · 1m 5sLog",
      "lintfailedattempt 2 · tree 0123456789ab · 7sLog",
    ]);
  });

  test("counts runs and requests apart and says cached requests reuse a run", async () => {
    vi.spyOn(loopRunService, "getChecks").mockResolvedValue(
      view({
        executions: [execution()],
        requests: [
          request([{ check: "unit", executionIds: ["exec-1"] }], { eventId: 1 }),
          request([{ check: "unit", executionIds: ["exec-1"], cached: true }], { eventId: 2 }),
        ],
      }),
    );

    render(<RunChecksSection runId="run-1" progress="a" />);
    fireEvent.click(await screen.findByRole("button", { name: /Checks \(1 run, 2 requests\)/ }));

    expect(
      screen.getByText("Cached or joined requests reuse an earlier run instead of running again."),
    ).toBeTruthy();
  });

  test("says a request that joined a run in progress reuses it too", async () => {
    vi.spyOn(loopRunService, "getChecks").mockResolvedValue(
      view({
        executions: [execution()],
        requests: [
          request([{ check: "unit", executionIds: ["exec-1"] }], { eventId: 1 }),
          request([{ check: "unit", executionIds: ["exec-1"], joined: true }], { eventId: 2 }),
        ],
      }),
    );

    render(<RunChecksSection runId="run-1" progress="a" />);
    fireEvent.click(await screen.findByRole("button", { name: /Checks \(1 run, 2 requests\)/ }));

    expect(screen.getByText(/Cached or joined requests reuse an earlier run/)).toBeTruthy();
  });

  test("uses the singular for one request and leaves out the hint when none was cached or joined", async () => {
    vi.spyOn(loopRunService, "getChecks").mockResolvedValue(
      view({
        executions: [execution(), execution({ id: "exec-2", attempt: 2 })],
        requests: [
          request([{ check: "unit", executionIds: ["exec-1", "exec-2"] }], { source: "node" }),
        ],
      }),
    );

    render(<RunChecksSection runId="run-1" progress="a" />);
    fireEvent.click(await screen.findByRole("button", { name: /Checks \(2 runs, 1 request\)/ }));

    expect(screen.queryByText(/reuse an earlier run/)).toBeNull();
  });

  test("titles a view with runs and no requests with the runs alone", async () => {
    vi.spyOn(loopRunService, "getChecks").mockResolvedValue(view({ executions: [execution()] }));

    render(<RunChecksSection runId="run-1" progress="a" />);

    expect((await screen.findByRole("button", { name: /Checks/ })).textContent).toMatch(
      /^▸Checks \(1 run\)$/,
    );
  });

  test("shows the log of an execution when asked, and hides it again", async () => {
    vi.spyOn(loopRunService, "getChecks").mockResolvedValue(view({ executions: [execution()] }));
    const getLog = vi
      .spyOn(loopRunService, "getCheckLog")
      .mockResolvedValue(logPage("1: 3 tests passed"));

    render(<RunChecksSection runId="run-1" progress="a" />);
    fireEvent.click(await screen.findByRole("button", { name: /Checks \(1 run/ }));
    fireEvent.click(screen.getByRole("button", { name: "Show log of unit attempt 1" }));

    expect(await screen.findByText("1: 3 tests passed")).toBeTruthy();
    expect(getLog).toHaveBeenCalledWith("run-1", "exec-1");

    fireEvent.click(screen.getByRole("button", { name: "Hide log of unit attempt 1" }));
    expect(screen.queryByText("1: 3 tests passed")).toBeNull();
  });

  test("says so when a log cannot be read", async () => {
    vi.spyOn(loopRunService, "getChecks").mockResolvedValue(view({ executions: [execution()] }));
    vi.spyOn(loopRunService, "getCheckLog").mockRejectedValue({
      status: 404,
      message: "Not Found",
    });

    render(<RunChecksSection runId="run-1" progress="a" />);
    fireEvent.click(await screen.findByRole("button", { name: /Checks \(1 run/ }));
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
    fireEvent.click(await screen.findByRole("button", { name: /Checks \(1 run/ }));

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
    fireEvent.click(await screen.findByRole("button", { name: /Checks \(1 run/ }));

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

    expect(await screen.findByRole("button", { name: /Checks \(1 run/ })).toBeTruthy();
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
    fireEvent.click(await screen.findByRole("button", { name: /Checks \(1 run/ }));
    expect(screen.getByText("running")).toBeTruthy();

    rerender(<RunChecksSection runId="run-1" progress="b" />);

    expect(await screen.findByText("passed")).toBeTruthy();
    expect(getChecks).toHaveBeenCalledTimes(2);
  });

  test("of the current run is read again while a check runs", async () => {
    vi.useFakeTimers();
    try {
      vi.spyOn(loopRunService, "getChecks")
        .mockResolvedValueOnce(
          view({ executions: [execution({ state: "running", durationSeconds: null })] }),
        )
        .mockResolvedValue(view({ executions: [execution()] }));

      render(<RunChecksSection runId="run-1" progress="a" live />);
      await act(async () => {});
      fireEvent.click(screen.getByRole("button", { name: /Checks \(1 run/ }));
      expect(screen.getByText("running")).toBeTruthy();
      await act(async () => {
        await vi.advanceTimersByTimeAsync(CHECKS_POLL_MS);
      });

      expect(screen.getByText("passed")).toBeTruthy();
    } finally {
      vi.useRealTimers();
    }
  });

  test("reads an open log of a running check again as it grows", async () => {
    const running = (lineCount: number) =>
      view({
        executions: [execution({ state: "running", durationSeconds: null, lineCount })],
      });
    const getChecks = vi.spyOn(loopRunService, "getChecks").mockResolvedValue(running(1));
    vi.spyOn(loopRunService, "getCheckLog")
      .mockResolvedValueOnce(logPage("line 1"))
      .mockResolvedValue(logPage("line 1\nline 2", { totalLines: 2, lastLine: 2 }));

    const { rerender } = render(<RunChecksSection runId="run-1" progress="a" />);
    fireEvent.click(await screen.findByRole("button", { name: /Checks \(1 run/ }));
    fireEvent.click(screen.getByRole("button", { name: "Show log of unit attempt 1" }));
    expect(await screen.findByText("line 1")).toBeTruthy();

    getChecks.mockResolvedValue(running(2));
    rerender(<RunChecksSection runId="run-1" progress="b" />);

    expect(await screen.findByText(/line 1\s+line 2/)).toBeTruthy();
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

function request(
  checks: { check: string; executionIds: string[]; cached?: boolean; joined?: boolean }[],
  overrides: Partial<RunCheckRequest> = {},
): RunCheckRequest {
  return {
    eventId: 10,
    timestamp: "2025-01-01T00:00:00Z",
    source: "agent",
    error: null,
    checks: checks.map((c) => ({
      check: c.check,
      treeHash: "0123456789abcdef0123456789abcdef01234567",
      cached: c.cached ?? false,
      joined: c.joined ?? false,
      executionIds: c.executionIds,
    })),
    ...overrides,
  };
}

function card(
  executions: RunCheckExecution[],
  req: RunCheckRequest,
  more: Partial<RunChecksView> = {},
) {
  return render(<CheckRunCard runId="run-1" request={req} view={view({ executions, ...more })} />);
}

const headline = () => screen.getByRole("button", { expanded: false });

describe("a test run card", () => {
  test("whose record could not be read says so instead of disappearing", () => {
    card([execution()], {
      ...request([]),
      source: null,
      error: "The record of this test run could not be read: bad",
    });

    expect(screen.getByLabelText("Test run").textContent).toContain("Test run could not be read");
    expect(screen.getByText("The record of this test run could not be read: bad")).toBeTruthy();
    expect(screen.queryByText("Tests passed")).toBeNull();
  });

  test("while running shows the check queued or running, how long it has run and its latest line", () => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date("2025-01-01T00:00:42Z"));
    try {
      card(
        [
          execution({
            state: "running",
            endedAt: null,
            durationSeconds: null,
            lineCount: 120,
            lastLine: "ok 3 of 10",
          }),
          execution({
            id: "exec-2",
            check: "lint",
            state: "queued",
            endedAt: null,
            durationSeconds: null,
          }),
        ],
        request([
          { check: "unit", executionIds: ["exec-1"] },
          { check: "lint", executionIds: ["exec-2"] },
        ]),
      );

      expect(headline().textContent).toContain("Tests running");
      expect(screen.getByText("42s · 120 lines")).toBeTruthy();
      expect(screen.getByText("ok 3 of 10")).toBeTruthy();
      expect(screen.getByText("queued")).toBeTruthy();
      act(() => {
        vi.advanceTimersByTime(2000);
      });
      expect(screen.getByText("44s · 120 lines")).toBeTruthy();
    } finally {
      vi.useRealTimers();
    }
  });

  test("passed shows the counts and duration at a glance", () => {
    card(
      [execution({ testCounts: { passed: 12, failed: 0, skipped: 1 } })],
      request([{ check: "unit", executionIds: ["exec-1"] }]),
    );

    expect(headline().textContent).toContain("Tests passed");
    expect(screen.getByText("12 passed · 1 skipped")).toBeTruthy();
    expect(screen.getByText("1m 5s")).toBeTruthy();
    expect(screen.getByLabelText("Test run").classList).toContain("wiv2-check-card-passed");
  });

  test("leaves out the attempts when there was only one", () => {
    card(
      [execution({ attempts: "passed 1/1", attemptCount: 1 })],
      request([{ check: "unit", executionIds: ["exec-1"] }]),
    );

    expect(screen.queryByText("passed 1/1")).toBeNull();
  });

  test("goes by the attempt count rather than the wording of the attempts", () => {
    card(
      [
        execution({ attempts: "passed 2/2", attemptCount: 1 }),
        execution({ id: "exec-2", check: "lint", attempts: "passed 1/1", attemptCount: 2 }),
      ],
      request([
        { check: "unit", executionIds: ["exec-1"] },
        { check: "lint", executionIds: ["exec-2"] },
      ]),
    );

    expect(screen.queryByText("passed 2/2")).toBeNull();
    expect(screen.getByText("passed 1/1")).toBeTruthy();
  });

  test("failed says so per check and overall, with the attempts when there were several", () => {
    card(
      [
        execution({ state: "passed", attempt: 1 }),
        execution({
          id: "exec-2",
          attempt: 2,
          state: "failed",
          testCounts: { passed: 11, failed: 1, skipped: 0 },
          attempts: "passed 1/2",
          attemptCount: 2,
        }),
      ],
      request([{ check: "unit", executionIds: ["exec-1", "exec-2"] }]),
    );

    expect(headline().textContent).toContain("Tests failed");
    expect(screen.getByText("11 passed · 1 failed")).toBeTruthy();
    expect(screen.getByText("passed 1/2")).toBeTruthy();
    expect(screen.getByLabelText("Test run").classList).toContain("wiv2-check-card-failed");
  });

  test("with several attempts shows the latest counts and the flaky tests beside them, and adds up their time", () => {
    const flakyTests = [{ name: "probe", description: "failed 2/3", message: null }];
    card(
      [
        execution({
          attempt: 1,
          durationSeconds: 3,
          testCounts: { passed: 100, failed: 0, skipped: 0 },
        }),
        execution({
          id: "exec-2",
          attempt: 2,
          durationSeconds: 4,
          state: "failed",
          testCounts: { passed: 99, failed: 1, skipped: 0 },
          failedTests: [{ name: "probe", message: "nope" }],
          attempts: "passed 1/3",
          attemptCount: 3,
          flakyTests,
        }),
        execution({
          id: "exec-3",
          attempt: 3,
          durationSeconds: 5,
          state: "failed",
          testCounts: { passed: 98, failed: 2, skipped: 0 },
          failedTests: [
            { name: "probe", message: "nope" },
            { name: "real", message: "broken" },
          ],
          attempts: "passed 1/3",
          attemptCount: 3,
          flakyTests,
        }),
      ],
      request([{ check: "unit", executionIds: ["exec-1", "exec-2", "exec-3"] }]),
    );

    expect(screen.getByText("98 passed · 2 failed · 1 flaky")).toBeTruthy();
    expect(screen.getByText("12s")).toBeTruthy();
  });

  test("shows no time while an attempt is still queued behind the finished ones", () => {
    card(
      [
        execution({ attempt: 1, durationSeconds: 3 }),
        execution({
          id: "exec-2",
          attempt: 2,
          state: "queued",
          endedAt: null,
          durationSeconds: null,
        }),
      ],
      request([{ check: "unit", executionIds: ["exec-1", "exec-2"] }]),
    );

    expect(screen.getByText("queued")).toBeTruthy();
    expect(screen.queryByText("3s")).toBeNull();
  });

  test("names where the request came from: a Check node, run_checks or a test command the agent typed", () => {
    const one = [{ check: "unit", executionIds: ["exec-1"] }];
    const { unmount } = card([execution()], request(one, { source: "command" }));
    expect(headline().textContent).toContain("test command");
    unmount();
    const node = card([execution()], request(one, { source: "node" }));
    expect(headline().textContent).toContain("Check node");
    node.unmount();
    card([execution()], request(one));
    expect(headline().textContent).toContain("run_checks");
  });

  test("a check that could not be run is an error, not a failure, and says why", () => {
    card(
      [execution({ state: "error", error: "The working directory is missing.", exitCode: null })],
      request([{ check: "unit", executionIds: ["exec-1"] }]),
    );

    expect(headline().textContent).toContain("Tests could not be run");
    expect(screen.getByText("The working directory is missing.")).toBeTruthy();
    const classes = screen.getByLabelText("Test run").classList;
    expect(classes).toContain("wiv2-check-card-error");
    expect(classes).not.toContain("wiv2-check-card-failed");
  });

  test("a cancelled check is not a failure either", () => {
    card(
      [execution({ state: "cancelled", exitCode: null })],
      request([{ check: "unit", executionIds: ["exec-1"] }]),
    );

    expect(headline().textContent).toContain("Tests cancelled");
    expect(screen.getByLabelText("Test run").classList).not.toContain("wiv2-check-card-failed");
  });

  test("a result served from the cache says so", () => {
    card([execution()], request([{ check: "unit", executionIds: ["exec-1"], cached: true }]));

    expect(screen.getByText("cached")).toBeTruthy();
  });

  test("shows the check's flaky tests and changed definition as warnings", () => {
    card(
      [
        execution({
          attempts: "passed 2/3",
          attemptCount: 3,
          flakyTests: [{ name: "Calc.Rounds", description: "failed 1/3", message: "off by one" }],
          warnings: ["flaky tests: Calc.Rounds (failed 1/3)"],
        }),
      ],
      request([{ check: "unit", executionIds: ["exec-1"] }]),
      {
        definitionWarnings: [
          { check: "unit", text: "definition changed in this branch" },
          { check: "e2e", text: "definition changed in this branch" },
        ],
      },
    );

    const warnings = screen.getByRole("note", { name: "Check warnings" });
    expect(warnings.textContent).toContain("unit: flaky tests: Calc.Rounds (failed 1/3)");
    expect(warnings.textContent).toContain("unit: definition changed in this branch");
    expect(warnings.textContent).not.toContain("e2e");
  });

  test("several checks of one request are one card, failed when one of them failed", () => {
    card(
      [
        execution(),
        execution({ id: "exec-2", check: "lint", state: "failed" }),
        execution({ id: "exec-3", check: "e2e" }),
      ],
      request([
        { check: "unit", executionIds: ["exec-1"] },
        { check: "lint", executionIds: ["exec-2"] },
        { check: "e2e", executionIds: ["exec-3"] },
      ]),
    );

    expect(screen.getAllByLabelText("Test run")).toHaveLength(1);
    expect(headline().textContent).toContain("Tests failed");
    for (const name of ["unit", "lint", "e2e"]) expect(screen.getByText(name)).toBeTruthy();
  });

  test("opens to each execution's tree, attempt, failed tests with their messages and log, tail first", async () => {
    const getLog = vi
      .spyOn(loopRunService, "getCheckLog")
      .mockImplementation((_run, _id, page) =>
        Promise.resolve(
          page
            ? logPage("1: compiling", { firstLine: 1, lastLine: 1, totalLines: 2, hasMore: true })
            : logPage("2: 1 failed", { firstLine: 2, lastLine: 2, totalLines: 2 }),
        ),
      );
    card(
      [
        execution({
          state: "failed",
          attempt: 2,
          exitCode: 1,
          failedTests: [{ name: "Calc.Adds", message: "expected 2, got 3" }],
        }),
      ],
      request([{ check: "unit", executionIds: ["exec-1"] }]),
    );

    expect(screen.queryByText("Calc.Adds")).toBeNull();
    fireEvent.click(headline());

    expect(screen.getByText(/^attempt 2 · tree/).textContent).toBe(
      "attempt 2 · tree 0123456789ab · exit 1",
    );
    expect(screen.getByText("Calc.Adds")).toBeTruthy();
    expect(screen.getByText("expected 2, got 3")).toBeTruthy();
    expect(await screen.findByText("2: 1 failed")).toBeTruthy();
    expect(getLog).toHaveBeenCalledWith("run-1", "exec-1");

    fireEvent.click(screen.getByRole("button", { name: "Load earlier lines (1 more)" }));
    expect(await screen.findByText(/1: compiling\s+2: 1 failed/)).toBeTruthy();
    expect(getLog).toHaveBeenLastCalledWith("run-1", "exec-1", { offset: 1, limit: 1 });

    fireEvent.click(screen.getByRole("button", { expanded: true }));
    expect(screen.queryByText("Calc.Adds")).toBeNull();
    expect(screen.getByText("unit")).toBeTruthy();
  });
});

function Shown() {
  const read = useRunChecks("run-1");
  return <div>{read && "view" in read ? read.view.executions[0]?.state : "unread"}</div>;
}

describe("the views of one run", () => {
  test("send one request and show the same answer", async () => {
    const getChecks = vi
      .spyOn(loopRunService, "getChecks")
      .mockResolvedValue(view({ executions: [execution()] }));

    render(
      <>
        <Shown />
        <Shown />
      </>,
    );

    expect(await screen.findAllByText("passed")).toHaveLength(2);
    expect(getChecks).toHaveBeenCalledTimes(1);
  });
});

function Live({ live }: { live: boolean }) {
  const read = useRunChecks("run-1", {}, live);
  return <div>{read && "view" in read ? read.view.executions[0]?.state : "unread"}</div>;
}

describe("a live run's checks", () => {
  test("are read again while one runs, and no more once none does", async () => {
    vi.useFakeTimers();
    try {
      const getChecks = vi
        .spyOn(loopRunService, "getChecks")
        .mockResolvedValueOnce(view({ executions: [execution({ state: "running" })] }))
        .mockResolvedValueOnce(view({ executions: [execution({ state: "running" })] }))
        .mockResolvedValue(view({ executions: [execution({ state: "passed" })] }));

      render(<Live live />);
      await act(async () => {});
      expect(screen.getByText("running")).toBeTruthy();
      for (let i = 0; i < 2; i++)
        await act(async () => {
          await vi.advanceTimersByTimeAsync(CHECKS_POLL_MS);
        });
      expect(screen.getByText("passed")).toBeTruthy();
      await act(async () => {
        await vi.advanceTimersByTimeAsync(CHECKS_POLL_MS * 3);
      });
      expect(getChecks).toHaveBeenCalledTimes(3);
    } finally {
      vi.useRealTimers();
    }
  });

  test("are read again after a read that failed, while one was running when last read", async () => {
    vi.useFakeTimers();
    try {
      vi.spyOn(loopRunService, "getChecks")
        .mockResolvedValueOnce(view({ executions: [execution({ state: "running" })] }))
        .mockRejectedValueOnce({ status: 502, message: "Bad Gateway" })
        .mockResolvedValue(view({ executions: [execution({ state: "passed" })] }));

      render(<Live live />);
      await act(async () => {});
      expect(screen.getByText("running")).toBeTruthy();
      await act(async () => {
        await vi.advanceTimersByTimeAsync(CHECKS_POLL_MS);
      });
      expect(screen.getByText("unread")).toBeTruthy();
      await act(async () => {
        await vi.advanceTimersByTimeAsync(CHECKS_POLL_MS);
      });

      expect(screen.getByText("passed")).toBeTruthy();
    } finally {
      vi.useRealTimers();
    }
  });

  test("of a run that is not current are read once", async () => {
    vi.useFakeTimers();
    try {
      const getChecks = vi
        .spyOn(loopRunService, "getChecks")
        .mockResolvedValue(view({ executions: [execution({ state: "running" })] }));

      render(<Live live={false} />);
      await act(async () => {
        await vi.advanceTimersByTimeAsync(CHECKS_POLL_MS * 3);
      });
      expect(getChecks).toHaveBeenCalledTimes(1);
    } finally {
      vi.useRealTimers();
    }
  });
});
