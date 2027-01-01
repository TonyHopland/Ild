import { afterEach, beforeEach, describe, expect, test, vi } from "vite-plus/test";
import { act, cleanup, fireEvent, render, screen } from "@testing-library/react";
import { MemoryRouter } from "react-router";
import { RequestDrafts } from "../../components/requestDrafts";
import { AnswerDrafts } from "../../components/workitem-v2/answerDrafts";
import { WorkItemStatus, type WorkItem } from "../../types";

// The detail's own hooks read the server: stood in for, with what they have read set by each test.
const server = vi.hoisted(() => ({
  outputs: "ready" as "loading" | "ready" | "error",
  current: true,
  run: null as object | null,
  reads: 0,
}));
vi.mock("../../components/workitem-v2/useWorkItemDetail", async () => {
  const { useEffect } = await import("react");
  return {
    useWorkItemDetail: () => {
      useEffect(() => {
        server.reads++;
      }, []);
      return {
        templates: [],
        runLock: { settledOf: () => 0 },
        feedbackOutputs: { status: server.outputs },
        outputsAreCurrent: server.current,
      };
    },
  };
});
vi.mock("../../components/workitem-v2/useRunView", () => ({
  useRunView: () => ({ messages: [], run: server.run }),
}));
vi.mock("../../hooks/useRenderedPrompt", () => ({ useFeedbackPrompt: () => null }));
vi.mock("../../components/workitem-v2/panels", () => ({
  FeedbackBanner: ({ held }: { held: boolean }) => (
    <textarea aria-label="Answer" data-held={held} />
  ),
  askedMessageOf: () => null,
  questionVisitOf: (_: unknown, run: { waitingRunNodeId?: string }) => run.waitingRunNodeId ?? "",
}));

const RUN = { id: "run-1", startedAt: "2026-10-01T08:00:00Z", nodes: [], templateVersion: 1 };

const { default: InboxDetail } = await import("./InboxDetail");

const item = {
  id: "wi-1",
  title: "Item",
  status: WorkItemStatus.HumanFeedback,
  humanFeedbackReason: "Node Failed",
  currentLoopRunId: "run-1",
  repositoryId: "repo-1",
} as WorkItem;

const detailOf = (shown: WorkItem) => (
  <MemoryRouter>
    <InboxDetail
      refresh={async () => true}
      entry={{ type: "parked", id: "parked:wi-1", item: shown } as never}
      staleId={null}
      unselectedNote={null}
      repository={null}
      repositories={{} as never}
      drafts={new AnswerDrafts()}
      requestDrafts={new RequestDrafts()}
      onRequestSettled={vi.fn()}
      onBack={vi.fn()}
    />
  </MemoryRouter>
);

beforeEach(() => {
  server.outputs = "ready";
  server.current = true;
  server.run = RUN;
  server.reads = 0;
  vi.useFakeTimers();
  vi.setSystemTime(new Date("2026-10-01T08:05:10Z"));
});
afterEach(() => {
  cleanup();
  vi.useRealTimers();
});

describe("the parked detail's running chip", () => {
  test("counts up while it is open", () => {
    render(detailOf(item));
    expect(screen.getByText(/running$/).textContent).toBe("5m 10s running");

    act(() => {
      vi.advanceTimersByTime(3 * 60_000);
    });
    expect(screen.getByText(/running$/).textContent).toBe("8m 10s running");
  });
});

describe("the parked detail's answers", () => {
  const field = () => screen.queryByRole("textbox", { name: "Answer" });

  test("wait for the run to be read", () => {
    server.outputs = "loading";
    server.run = null;
    const view = render(detailOf(item));
    expect(field()).toBeNull();

    server.outputs = "ready";
    server.run = RUN;
    view.rerender(detailOf({ ...item }));

    expect(field()).not.toBeNull();
  });

  test("are held, in the same box, while an item that moved is read again", () => {
    const view = render(detailOf(item));
    const typed = field()!;
    const moved = { ...item, updatedAt: "2026-10-01T08:04:00Z" };

    server.outputs = "loading";
    view.rerender(detailOf(moved));
    expect(field()).toBe(typed);
    expect(typed.dataset.held).toBe("true");

    server.outputs = "ready";
    view.rerender(detailOf(moved));
    expect(field()).toBe(typed);
    expect(typed.dataset.held).toBe("false");
  });

  test("are held while only the item's time moved, though its outputs are still offered", () => {
    const view = render(detailOf(item));

    server.current = false;
    view.rerender(detailOf({ ...item, updatedAt: "2026-10-01T08:04:00Z" }));

    expect(field()!.dataset.held).toBe("true");
  });

  test("get a new box when the run turns out to ask another question", () => {
    const view = render(detailOf(item));
    const typed = field();

    server.run = { ...RUN, waitingRunNodeId: "visit-2" };
    view.rerender(detailOf({ ...item, updatedAt: "2026-10-01T08:04:00Z" }));

    expect(field()).not.toBeNull();
    expect(field()).not.toBe(typed);
  });

  test("stay while an item whose run has not moved is read again", () => {
    const view = render(detailOf(item));
    const typed = field();

    server.outputs = "loading";
    view.rerender(detailOf({ ...item, previewState: "running" }));

    expect(field()).toBe(typed);
  });

  test("say when the run cannot be read, and read it again on request", () => {
    server.outputs = "error";
    server.run = null;
    render(detailOf(item));
    expect(screen.getByRole("alert").textContent).toContain("could not be read");
    expect(field()).toBeNull();

    fireEvent.click(screen.getByRole("button", { name: "Try again" }));

    expect(server.reads).toBe(2);
  });
});
