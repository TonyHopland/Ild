import { afterEach, describe, expect, test } from "vite-plus/test";
import { cleanup, render, screen } from "@testing-library/react";
import TaskboardColumn from "./TaskboardColumn";
import { heldBy } from "../test-fixtures/claims";
import { WorkItem, WorkItemStatus } from "../types";
import { TASKBOARD_COLUMNS } from "../utils/taskboardColumns";

afterEach(cleanup);

const NOTE =
  "ILD starts the top-most item that can start; a waiting item doesn't hold up the ones below it.";

function item(id: string, status: WorkItemStatus): WorkItem {
  return {
    id,
    title: `Item ${id}`,
    description: "",
    status,
    priority: 0,
    tags: [],
    repositoryId: "repo-1",
    prUrl: null,
    pullRequestBranch: null,
    humanFeedbackReason: null,
    humanFeedbackActions: null,
    createdAt: "2026-01-01T00:00:00Z",
    startedAt: null,
    completedAt: null,
    currentLoopRunId: null,
    dependencyIds: [],
  };
}

function renderColumn(status: WorkItemStatus, label: string, alone: boolean) {
  render(
    <TaskboardColumn
      status={status}
      label={label}
      workItems={[item("a", WorkItemStatus.Ready), item("b", WorkItemStatus.WorkQueue)]}
      total={2}
      onWorkItemUpdate={() => {}}
      alone={alone}
      foldChoice={false}
      onMoveCard={() => {}}
      onFoldChange={() => {}}
    />,
  );
}

describe("the Work queue column's order note", () => {
  test("a Work queue column with cards offers it from a focusable info icon", () => {
    renderColumn(WorkItemStatus.WorkQueue, "Work queue", false);

    const info = screen.getByRole("img", { name: "How ILD picks from Work queue" });
    expect(info.tabIndex).toBe(0);
    expect(info.getAttribute("title")).toBe(NOTE);
    const describedBy = info.getAttribute("aria-describedby")!;
    expect(document.getElementById(describedBy)?.textContent).toBe(NOTE);
  });

  test("on a phone, where there is no header, the Work queue column spells it out", () => {
    renderColumn(WorkItemStatus.WorkQueue, "Work queue", true);

    expect(screen.getByText(NOTE)).toBeTruthy();
  });

  test.each(
    TASKBOARD_COLUMNS.filter((c) => c.key !== WorkItemStatus.WorkQueue).flatMap((c) => [
      [c.label, c.key, false],
      [c.label, c.key, true],
    ]) as [string, WorkItemStatus, boolean][],
  )("the %s column does not show it (alone: %s)", (label, key, alone) => {
    renderColumn(key, label, alone);

    expect(screen.queryByRole("img", { name: /How ILD picks/ })).toBeNull();
    expect(screen.queryByText(NOTE)).toBeNull();
    expect(document.body.textContent).not.toContain("top-most item");
  });
});

describe("the Waiting for you column", () => {
  const held = { ...item("a", WorkItemStatus.HumanFeedback), claim: heldBy("Gaming PC") };
  const column = (workItems: WorkItem[], waitingElsewhere?: number) =>
    render(
      <TaskboardColumn
        status={WorkItemStatus.HumanFeedback}
        label="Waiting for you"
        workItems={workItems}
        total={workItems.length}
        waitingElsewhere={waitingElsewhere}
        onWorkItemUpdate={() => {}}
        foldChoice
        onMoveCard={() => {}}
        onFoldChange={() => {}}
      />,
    );

  test.each([undefined, 1])(
    "counts what waits here apart from what waits on other ILDs (server: %s)",
    (waitingElsewhere) => {
      column([held, item("b", WorkItemStatus.HumanFeedback)], waitingElsewhere);
      expect(
        screen.getByRole("button", {
          name: "Waiting for you: 1 item, 1 on other ILDs. Show column",
        }),
      ).toBeTruthy();
    },
  );
});

describe("the Work queue column's count of items this ILD cannot start", () => {
  const blocked = {
    ...item("a", WorkItemStatus.Ready),
    startBlock: { kind: "noLoopSet" as const, reason: "No loop set." },
  };
  const column = (props: { total?: number; folded?: boolean; cannotStart?: number }) =>
    render(
      <TaskboardColumn
        status={WorkItemStatus.WorkQueue}
        label="Work queue"
        workItems={[blocked, item("b", WorkItemStatus.Ready)]}
        total={props.total ?? 2}
        cannotStart={props.cannotStart}
        onWorkItemUpdate={() => {}}
        foldChoice={props.folded ?? false}
        onMoveCard={() => {}}
        onFoldChange={() => {}}
      />,
    );

  test("counts the loaded cards, and says so when there are more", () => {
    const { unmount } = column({});
    expect(screen.getByText("1 cannot start here")).toBeTruthy();
    unmount();
    column({ total: 30 });
    expect(screen.getByText("1+ cannot start here")).toBeTruthy();
  });

  test("goes by the server's count when it gives one", () => {
    const { unmount } = column({ total: 30, cannotStart: 0 });
    expect(screen.queryByText(/cannot start here/)).toBeNull();
    unmount();
    column({ total: 30, cannotStart: 12 });
    expect(screen.getByText("12 cannot start here")).toBeTruthy();
  });

  test("a folded column says it in its name", () => {
    column({ folded: true });
    expect(
      screen.getByRole("button", { name: "Work queue: 2 items, 1 cannot start here. Show column" }),
    ).toBeTruthy();
  });
});
