import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { render, screen, cleanup, act, fireEvent } from "@testing-library/react";
import WorkItemCard from "./WorkItemCard";
import { heldBy, lapsedFrom } from "../test-fixtures/claims";
import { WorkItem, WorkItemStatus } from "../types";

afterEach(() => {
  cleanup();
  vi.useRealTimers();
});

function makeItem(overrides: Partial<WorkItem> = {}): WorkItem {
  return {
    id: "1",
    title: "Item A",
    description: "desc",
    status: WorkItemStatus.Running,
    priority: 0,
    tags: [],
    loopTemplateId: "",
    loopTemplateVersion: "",
    repositoryId: "",
    prUrl: null,
    pullRequestBranch: null,
    humanFeedbackReason: null,
    humanFeedbackActions: null,
    createdAt: new Date().toISOString(),
    startedAt: null,
    completedAt: null,
    currentLoopRunId: null,
    currentNodeLabel: null,
    dependencyIds: [],
    ...overrides,
  };
}

describe("a card of an item another ILD holds", () => {
  test("names the ILD, is not dragged, and leaves arrow keys to the board to answer", () => {
    const onMove = vi.fn();
    render(<WorkItemCard workItem={makeItem({ claim: heldBy("Gaming PC") })} onMove={onMove} />);

    const card = screen.getByRole("button", { name: /^Item A, status Running, Claimed by/ });
    expect(screen.getByText("Last seen 2 min ago")).toBeTruthy();
    expect(card.getAttribute("draggable")).toBe("false");
    fireEvent.keyDown(card, { key: "ArrowRight" });
    expect(onMove).toHaveBeenCalledWith(expect.objectContaining({ id: "1" }), "next");
  });

  test("says that the ILD of a lapsed item stopped answering", () => {
    render(
      <WorkItemCard
        workItem={makeItem({
          status: WorkItemStatus.HumanFeedback,
          claim: lapsedFrom("Gaming PC"),
        })}
      />,
    );

    expect(screen.getByText("Gaming PC stopped answering")).toBeTruthy();
  });

  test("says when it becomes free once that ILD has gone silent", () => {
    const at = (minutes: number) => new Date(Date.now() + minutes * 60_000).toISOString();
    const claim = heldBy("Gaming PC", { lastSeenAt: at(-6), expiresAt: at(9.5) });
    render(<WorkItemCard workItem={makeItem({ claim })} />);

    expect(screen.getByText("Last seen 6 min ago, free in 9 min")).toBeTruthy();
  });
});

describe("WorkItemCard", () => {
  test("marks the loop the item runs by its present name, not a tag that names another", () => {
    const item = makeItem({ loopName: "Builder", tags: ["Developer", "frontend"] });
    render(<WorkItemCard workItem={item} loopTemplateNames={["Builder", "Developer"]} />);

    expect(screen.getByTitle("Runs the Builder loop").textContent).toBe("Builder");
    expect(screen.queryByTitle("Runs the Developer loop")).toBeNull();
    expect(screen.getByText("Developer")).toBeTruthy();
  });

  test.each([
    ["running", "Preview is running", "green"],
    ["starting", "Preview is starting", "amber"],
    ["partial", "Preview is partially running", "amber"],
    ["failed", "Preview has a failed service", "red"],
  ])("a %s preview shows a %s dot", (previewState, label, tone) => {
    render(<WorkItemCard workItem={makeItem({ previewState })} />);

    const dot = screen.getByRole("img", { name: label });
    expect(dot.className).toContain(`qa-active-dot--${tone}`);
  });

  test("a stopped preview, or one reported by an older server, shows no dot", () => {
    const { rerender } = render(<WorkItemCard workItem={makeItem({ previewState: "stopped" })} />);
    expect(screen.queryByRole("img")).toBeNull();

    rerender(<WorkItemCard workItem={makeItem({ isPreviewRunning: true })} />);
    expect(screen.queryByRole("img")).toBeNull();
  });

  test("a running card shows Preparing container instead of the step while its container is made", () => {
    render(
      <WorkItemCard workItem={makeItem({ currentNodeLabel: "Start", preparingContainer: true })} />,
    );

    expect(screen.getByText("Preparing container")).toBeTruthy();
    expect(screen.queryByText("Start")).toBeNull();
    expect(screen.getByRole("button").getAttribute("aria-label")).toContain("preparing container");
  });

  test("a running card shows its step once the container is ready", () => {
    render(<WorkItemCard workItem={makeItem({ currentNodeLabel: "Start" })} />);

    expect(screen.getByText("Start")).toBeTruthy();
    expect(screen.queryByText("Preparing container")).toBeNull();
  });

  test("dragging a card offers it as a move, carrying its id", () => {
    render(<WorkItemCard workItem={makeItem({ id: "42" })} />);
    const dataTransfer = { setData: vi.fn(), effectAllowed: "uninitialized" };

    fireEvent.dragStart(screen.getByRole("button"), { dataTransfer });

    expect(dataTransfer.effectAllowed).toBe("move");
    expect(dataTransfer.setData).toHaveBeenCalledWith("text/plain", "42");
    expect(dataTransfer.setData).toHaveBeenCalledWith("application/x-ild-work-item", "42");
  });

  test("shows the repository name beside the id", () => {
    render(<WorkItemCard workItem={makeItem({ id: "42" })} repositoryName="example-repo" />);

    const idLine = screen.getByText("#42").parentElement!;
    expect(idLine.textContent).toContain("example-repo");
  });

  test("shows no repository when its name is unknown", () => {
    const { container } = render(<WorkItemCard workItem={makeItem()} />);

    expect(container.querySelector(".work-item-repository")).toBeNull();
  });

  test("shows the current step and elapsed time for a running item", () => {
    const base = new Date("2026-06-14T12:00:00Z").getTime();
    vi.useFakeTimers();
    vi.setSystemTime(base);

    render(
      <WorkItemCard
        workItem={makeItem({
          status: WorkItemStatus.Running,
          currentNodeLabel: "implement-change",
          // Started 90 seconds ago.
          startedAt: new Date(base - 90_000).toISOString(),
        })}
      />,
    );

    expect(screen.getByText("implement-change")).toBeTruthy();
    expect(screen.getByText("1m 30s")).toBeTruthy();
  });

  test("ticks the elapsed time forward while running", () => {
    const base = new Date("2026-06-14T12:00:00Z").getTime();
    vi.useFakeTimers();
    vi.setSystemTime(base);

    render(
      <WorkItemCard
        workItem={makeItem({
          status: WorkItemStatus.Running,
          startedAt: new Date(base - 90_000).toISOString(),
        })}
      />,
    );

    expect(screen.getByText("1m 30s")).toBeTruthy();

    // advanceTimersByTime also moves the mocked clock forward, so the next
    // interval tick reads a Date.now() one second later.
    act(() => {
      vi.advanceTimersByTime(1_000);
    });

    expect(screen.getByText("1m 31s")).toBeTruthy();
  });

  test("does not show running details for items that are not running", () => {
    render(
      <WorkItemCard
        workItem={makeItem({
          status: WorkItemStatus.Backlog,
          currentNodeLabel: "implement-change",
          startedAt: new Date().toISOString(),
        })}
      />,
    );

    expect(screen.queryByText("implement-change")).toBeNull();
  });

  test("marks tags that name a loop template, leaving free-form tags plain", () => {
    render(
      <WorkItemCard
        workItem={makeItem({ status: WorkItemStatus.Backlog, tags: ["Bug Fix", "urgent"] })}
        loopTemplateNames={["Bug Fix"]}
      />,
    );

    const loopTag = screen.getByText("Bug Fix");
    const plainTag = screen.getByText("urgent");
    expect(loopTag.className).toContain("work-item-tag--loop");
    expect(plainTag.className).not.toContain("work-item-tag--loop");
  });

  test("matches loop tags case-insensitively and leaves tags plain without templates", () => {
    const { rerender } = render(
      <WorkItemCard
        workItem={makeItem({ status: WorkItemStatus.Backlog, tags: ["bug fix"] })}
        loopTemplateNames={["Bug Fix"]}
      />,
    );
    expect(screen.getByText("bug fix").className).toContain("work-item-tag--loop");

    // With no loop templates known, the same tag renders as a plain label.
    rerender(
      <WorkItemCard
        workItem={makeItem({ status: WorkItemStatus.Backlog, tags: ["bug fix"] })}
        loopTemplateNames={[]}
      />,
    );
    expect(screen.getByText("bug fix").className).not.toContain("work-item-tag--loop");
  });

  test("shows PR status badges while parked awaiting merge", () => {
    render(
      <WorkItemCard
        workItem={makeItem({
          status: WorkItemStatus.HumanFeedback,
          humanFeedbackReason: "PR Awaiting Merge",
          prStatus: {
            state: "open",
            merged: false,
            mergeable: true,
            mergeableState: "clean",
            ci: "Passed",
            approved: true,
            changesRequested: false,
          },
        })}
      />,
    );

    expect(screen.getByText("Open")).toBeTruthy();
    expect(screen.getByText("CI passed")).toBeTruthy();
    expect(screen.getByText("Approved")).toBeTruthy();
    // A clean, non-rejected PR shows neither of the failure-tone badges.
    expect(screen.queryByText("Changes requested")).toBeNull();
    expect(screen.queryByText("Merge conflict")).toBeNull();
  });

  // WI-203 "PR disappears". The PR badges above are gated on the item being
  // parked at a PR node, so a card loses every trace of its PR the moment it
  // lands in Done. An item that produced PRs has to keep saying so on the
  // board. The marker is `.work-item-pr-history`, mirroring the existing
  // `.work-item-pr-badges` convention; copy and styling are open.
  test("a Done card still shows it has a PR", () => {
    const { container } = render(
      <WorkItemCard
        workItem={makeItem({
          status: WorkItemStatus.Done,
          // Finished run, so no current run to project a prUrl from.
          prUrl: null,
          prStatus: null,
          pullRequests: [
            { url: "https://forgejo.example.com/repo/pulls/42", runId: "run-1", merged: true },
          ],
        })}
      />,
    );

    expect(container.querySelector(".work-item-pr-history")).not.toBeNull();
  });

  test("a Done card shows how many PRs were opened when there were several", () => {
    const { container } = render(
      <WorkItemCard
        workItem={makeItem({
          status: WorkItemStatus.Done,
          prUrl: null,
          pullRequests: [
            { url: "https://forgejo.example.com/repo/pulls/12", runId: "run-3", merged: true },
            { url: "https://forgejo.example.com/repo/pulls/11", runId: "run-2", merged: false },
            { url: "https://forgejo.example.com/repo/pulls/10", runId: "run-1", merged: false },
          ],
        })}
      />,
    );

    // Three PRs were opened against this item; one indicator is not enough —
    // the board has to say all three exist.
    expect(container.querySelector(".work-item-pr-history")?.textContent).toContain("3");
  });

  test("a card with no PR history shows no PR indicator", () => {
    const { container } = render(
      <WorkItemCard workItem={makeItem({ status: WorkItemStatus.Done, pullRequests: [] })} />,
    );

    expect(container.querySelector(".work-item-pr-history")).toBeNull();
  });

  test("surfaces a failing PR's conflict and changes-requested badges", () => {
    render(
      <WorkItemCard
        workItem={makeItem({
          status: WorkItemStatus.HumanFeedback,
          humanFeedbackReason: "PR Awaiting Merge",
          prStatus: {
            state: "open",
            merged: false,
            mergeable: false,
            mergeableState: "dirty",
            ci: "Failed",
            approved: false,
            changesRequested: true,
          },
        })}
      />,
    );

    expect(screen.getByText("CI failed")).toBeTruthy();
    expect(screen.getByText("Changes requested")).toBeTruthy();
    expect(screen.getByText("Merge conflict")).toBeTruthy();
  });

  test("hides PR status badges when not parked awaiting merge", () => {
    const prStatus = {
      state: "open",
      merged: false,
      mergeable: true,
      mergeableState: "clean",
      ci: "Passed" as const,
      approved: false,
      changesRequested: false,
    };

    // Same snapshot, but a running item must not surface the PR tags — they are
    // scoped to the awaiting-merge park.
    render(<WorkItemCard workItem={makeItem({ status: WorkItemStatus.Running, prStatus })} />);
    expect(screen.queryByText("CI passed")).toBeNull();

    cleanup();

    // Parked for a different reason: still no PR tags.
    render(
      <WorkItemCard
        workItem={makeItem({
          status: WorkItemStatus.HumanFeedback,
          humanFeedbackReason: "Node Failed",
          prStatus,
        })}
      />,
    );
    expect(screen.queryByText("CI passed")).toBeNull();
  });

  test("omits the step when a running item has no current node label", () => {
    const base = new Date("2026-06-14T12:00:00Z").getTime();
    vi.useFakeTimers();
    vi.setSystemTime(base);

    const { container } = render(
      <WorkItemCard
        workItem={makeItem({
          status: WorkItemStatus.Running,
          currentNodeLabel: null,
          startedAt: new Date(base - 5_000).toISOString(),
        })}
      />,
    );

    // Elapsed time still shows, but there is no step pill.
    expect(screen.getByText("5s")).toBeTruthy();
    expect(container.querySelector(".work-item-step")).toBeNull();
  });

  test("a Ready card held by its repository's parallelism limit says so", () => {
    render(
      <WorkItemCard
        workItem={makeItem({
          status: WorkItemStatus.Ready,
          repositoryParallelismHold: { inProgress: 2, limit: 1 },
        })}
      />,
    );

    expect(
      screen.getByText("Waiting: repository parallelism limit (2/1 in progress)"),
    ).toBeTruthy();
  });

  test("a Ready card without a parallelism hold shows no waiting reason", () => {
    const { container } = render(
      <WorkItemCard
        workItem={makeItem({ status: WorkItemStatus.Ready, repositoryParallelismHold: null })}
      />,
    );

    expect(container.textContent).not.toContain("repository parallelism limit");
  });

  describe("the waiting reason pill of a Work queue column card", () => {
    const PILLS = [
      "Waiting on dependencies",
      "Waiting: repository parallelism limit (3/3 in progress)",
      "Scheduler paused",
      "Ready",
      "Missing repository",
      "Waiting for a free slot: 4 of 4 in use, 4 waiting for you",
    ];
    const hold = { inProgress: 3, limit: 3 };
    const full = { inUse: 4, limit: 4, waitingForPerson: 4 };

    test.each([
      ["a Work queue item", { status: WorkItemStatus.WorkQueue }, false, PILLS[0]],
      ["a Work queue item while paused", { status: WorkItemStatus.WorkQueue }, true, PILLS[0]],
      [
        "a Ready item held by its repository",
        { status: WorkItemStatus.Ready, repositoryParallelismHold: hold },
        false,
        PILLS[1],
      ],
      [
        "a Ready item held by its repository while paused",
        { status: WorkItemStatus.Ready, repositoryParallelismHold: hold },
        true,
        PILLS[1],
      ],
      [
        "a Ready item while paused",
        { status: WorkItemStatus.Ready, repositoryParallelismHold: null },
        true,
        PILLS[2],
      ],
      [
        "a Ready item this ILD cannot start, held and paused",
        {
          status: WorkItemStatus.Ready,
          repositoryParallelismHold: hold,
          startBlock: { kind: "missingRepository", reason: "" },
        },
        true,
        PILLS[4],
      ],
      [
        "a Ready item waiting for a free slot",
        { status: WorkItemStatus.Ready, concurrencyLimitHold: full },
        false,
        PILLS[5],
      ],
      [
        "a Ready item waiting for a free slot while paused",
        { status: WorkItemStatus.Ready, concurrencyLimitHold: full },
        true,
        PILLS[2],
      ],
      [
        "a Ready item held by its repository and waiting for a free slot",
        {
          status: WorkItemStatus.Ready,
          repositoryParallelismHold: hold,
          concurrencyLimitHold: full,
        },
        false,
        PILLS[1],
      ],
      [
        "a Ready item with the scheduler running",
        { status: WorkItemStatus.Ready, repositoryParallelismHold: null },
        false,
        PILLS[3],
      ],
      [
        "a Ready item before the scheduler state is known",
        { status: WorkItemStatus.Ready, repositoryParallelismHold: null },
        undefined,
        PILLS[3],
      ],
    ] as [string, Partial<WorkItem>, boolean | undefined, string][])(
      "%s shows exactly one pill",
      (_name, overrides, schedulerPaused, expected) => {
        render(<WorkItemCard workItem={makeItem(overrides)} schedulerPaused={schedulerPaused} />);

        const pills = screen.getAllByText(expected);
        expect(pills).toHaveLength(1);
        expect(pills[0].classList.contains("pill")).toBe(true);
        for (const other of PILLS.filter((p) => p !== expected)) {
          expect(screen.queryByText(other)).toBeNull();
        }
      },
    );

    test.each([WorkItemStatus.Backlog, WorkItemStatus.Running, WorkItemStatus.Done])(
      "a %s card shows no waiting reason pill, even while paused",
      (status) => {
        render(<WorkItemCard workItem={makeItem({ status })} schedulerPaused />);

        for (const pill of PILLS) expect(screen.queryByText(pill)).toBeNull();
      },
    );

    test("a loop this ILD does not have is named, also on an item that waits on dependencies", () => {
      render(
        <WorkItemCard
          workItem={makeItem({
            status: WorkItemStatus.WorkQueue,
            startBlock: { kind: "missingLoop", name: "Fast", reason: "" },
          })}
        />,
      );
      expect(screen.getByText("Missing loop: Fast")).toBeTruthy();
      expect(screen.queryByText("Waiting on dependencies")).toBeNull();
    });

    test("a Ready card this ILD cannot start looks held", () => {
      const { container } = render(
        <WorkItemCard
          workItem={makeItem({
            status: WorkItemStatus.Ready,
            startBlock: { kind: "noRepositoryAddress", reason: "" },
          })}
        />,
      );
      expect(container.querySelector(".work-item-card--held")).toBeTruthy();
    });

    test("held and paused Ready cards share a muted look a plain Ready or Work queue card lacks", () => {
      const classesOf = (overrides: Partial<WorkItem>, schedulerPaused: boolean) => {
        const { container } = render(
          <WorkItemCard workItem={makeItem(overrides)} schedulerPaused={schedulerPaused} />,
        );
        const classes = Array.from(container.querySelector("[data-work-item-id]")!.classList);
        cleanup();
        return classes;
      };
      const held = classesOf(
        { status: WorkItemStatus.Ready, repositoryParallelismHold: hold },
        false,
      );
      const paused = classesOf({ status: WorkItemStatus.Ready }, true);
      const plain = classesOf({ status: WorkItemStatus.Ready }, false);
      const queued = classesOf({ status: WorkItemStatus.WorkQueue }, true);

      const muted = held.filter(
        (c) => paused.includes(c) && !plain.includes(c) && !queued.includes(c),
      );
      expect(muted).not.toHaveLength(0);
    });
  });
});

function makeQueuedItem(overrides: Partial<WorkItem>): WorkItem {
  return {
    id: "wi-1",
    title: "Queued item",
    description: "",
    status: WorkItemStatus.Ready,
    priority: 0,
    tags: [],
    repositoryId: "repo-1",
    createdAt: "2026-01-01T00:00:00Z",
    startedAt: null,
    completedAt: null,
    currentLoopRunId: null,
    dependencyIds: [],
    ...overrides,
  } as WorkItem;
}

describe("a Work queue column card's accessible name", () => {
  test.each([
    [{ status: WorkItemStatus.WorkQueue }, false, "status Work queue, Waiting on dependencies."],
    [
      { status: WorkItemStatus.Ready, repositoryParallelismHold: { inProgress: 2, limit: 2 } },
      false,
      "status Ready, Waiting: repository parallelism limit (2/2 in progress).",
    ],
    [{ status: WorkItemStatus.Ready }, true, "status Ready, Scheduler paused."],
    [{ status: WorkItemStatus.Ready }, false, "status Ready."],
  ] as [Partial<WorkItem>, boolean, string][])(
    "names why the item waits: %o paused=%s",
    (overrides, schedulerPaused, expected) => {
      render(
        <WorkItemCard workItem={makeQueuedItem(overrides)} schedulerPaused={schedulerPaused} />,
      );

      expect(screen.getByRole("button").getAttribute("aria-label")).toBe(
        `Queued item, ${expected} Use left and right arrow keys to move between columns.`,
      );
    },
  );
});

describe("WorkItemCard pending requests", () => {
  test.each([
    [1, "1 request"],
    [3, "3 requests"],
  ])("%i pending shows %s", (count, label) => {
    render(<WorkItemCard workItem={makeItem({ pendingRequestCount: count })} />);

    expect(screen.getByText(label)).toBeTruthy();
  });

  test("none pending shows no badge", () => {
    render(<WorkItemCard workItem={makeItem({ pendingRequestCount: 0 })} />);

    expect(screen.queryByText(/requests?$/)).toBeNull();
  });
});

describe("WorkItemCard permissions", () => {
  const defaults = {
    openPr: "allow",
    merge: "ask",
    prComments: "allow",
    issueComments: "ask",
    createWorkItems: "ask",
  } as const;

  test("names Merge and Open PR when the item's differ from the repository's", () => {
    render(
      <WorkItemCard
        workItem={makeItem({ permissions: { ...defaults, merge: "allow", openPr: "ask" } })}
        defaultPermissions={defaults}
      />,
    );

    expect(screen.getByText("Merge PR: Allow")).toBeTruthy();
    expect(screen.getByText("Open PR: Ask")).toBeTruthy();
  });

  test("shows nothing for an item on the defaults, or for a permission the card does not name", () => {
    const { container, rerender } = render(
      <WorkItemCard
        workItem={makeItem({ permissions: { ...defaults } })}
        defaultPermissions={defaults}
      />,
    );
    expect(container.querySelector(".work-item-permissions")).toBeNull();

    rerender(
      <WorkItemCard
        workItem={makeItem({ permissions: { ...defaults, createWorkItems: "allow" } })}
        defaultPermissions={defaults}
      />,
    );
    expect(container.querySelector(".work-item-permissions")).toBeNull();
  });

  test("shows nothing while the repository's defaults are not known", () => {
    const { container } = render(
      <WorkItemCard workItem={makeItem({ permissions: { ...defaults, merge: "allow" } })} />,
    );
    expect(container.querySelector(".work-item-permissions")).toBeNull();
  });
});

test("a Ready card whose branch is in use says which branch it waits for", () => {
  render(
    <WorkItemCard
      workItem={makeItem({
        status: WorkItemStatus.Ready,
        branchNameOverride: "feature/x",
        branchHold: { reason: "The branch feature/x is in use by #12" },
      })}
    />,
  );

  expect(screen.getByText("Waiting for branch feature/x")).toBeTruthy();
});
