import { afterEach, beforeEach, describe, expect, test, vi } from "vite-plus/test";
import { act, cleanup, render, screen } from "@testing-library/react";
import { MemoryRouter } from "react-router";
import { AnswerDrafts } from "../../components/workitem-v2/answerDrafts";
import { WorkItemStatus, type WorkItem } from "../../types";

// The detail's own hooks read the server: stood in for, so only the running chip is under test.
vi.mock("../../components/workitem-v2/useWorkItemDetail", () => ({
  useWorkItemDetail: () => ({ templates: [], runLock: { settledOf: () => 0 } }),
}));
vi.mock("../../components/workitem-v2/useRunView", () => ({
  useRunView: () => ({
    messages: [],
    run: { id: "run-1", startedAt: "2026-10-01T08:00:00Z", nodes: [], templateVersion: 1 },
  }),
}));
vi.mock("../../hooks/useRenderedPrompt", () => ({ useFeedbackPrompt: () => null }));
vi.mock("../../components/workitem-v2/panels", () => ({
  FeedbackBanner: () => null,
  askedMessageOf: () => null,
}));

const { default: InboxDetail } = await import("./InboxDetail");

const item = {
  id: "wi-1",
  title: "Item",
  status: WorkItemStatus.HumanFeedback,
  humanFeedbackReason: "Node Failed",
  currentLoopRunId: "run-1",
  repositoryId: "repo-1",
} as WorkItem;

beforeEach(() => {
  vi.useFakeTimers();
  vi.setSystemTime(new Date("2026-10-01T08:05:10Z"));
});
afterEach(() => {
  cleanup();
  vi.useRealTimers();
});

describe("the parked detail's running chip", () => {
  test("counts up while it is open", () => {
    render(
      <MemoryRouter>
        <InboxDetail
          entry={{ type: "parked", id: "parked:wi-1", item } as never}
          staleId={null}
          unselectedNote={null}
          repository={null}
          repositories={{} as never}
          drafts={new AnswerDrafts()}
          onRequestSettled={vi.fn()}
          onBack={vi.fn()}
        />
      </MemoryRouter>,
    );
    expect(screen.getByText(/running$/).textContent).toBe("5m 10s running");

    act(() => {
      vi.advanceTimersByTime(3 * 60_000);
    });
    expect(screen.getByText(/running$/).textContent).toBe("8m 10s running");
  });
});
