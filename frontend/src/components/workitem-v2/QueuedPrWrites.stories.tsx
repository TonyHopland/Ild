import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, fn, within } from "storybook/test";
import { QueuedPrWrites } from "./panels";
import type { WorkItem, PrQueuedWrite } from "../../types";
import type { WorkItemDetail } from "./useWorkItemDetail";

const workItem = { id: "wi-1", currentLoopRunId: "run-1" } as unknown as WorkItem;

function write(overrides: Partial<PrQueuedWrite> = {}): PrQueuedWrite {
  return {
    id: "w1",
    kind: "reply",
    targetId: "4049159495",
    body: "That compiles; the allocation is hoisted out of the loop.",
    path: "src/A.cs",
    line: 10,
    queuedAt: "2026-09-20T12:00:00Z",
    ...overrides,
  };
}

function detailOf(writes: PrQueuedWrite[]) {
  return {
    currentRun: { prQueuedWrites: writes },
    refreshCurrentRun: fn().mockResolvedValue(undefined),
  } as unknown as WorkItemDetail;
}

const meta = {
  title: "WorkItem/QueuedPrWrites",
  component: QueuedPrWrites,
  args: { workItem },
} satisfies Meta<typeof QueuedPrWrites>;

export default meta;
type Story = StoryObj<typeof meta>;

/** PR comments = Allow: the writes go out at the next visit unless dropped. */
export const Allow: Story = {
  args: { detail: detailOf([write(), write({ id: "w2", kind: "resolve", body: null })]) },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getAllByRole("button", { name: "Drop" })).toHaveLength(2);
  },
};

/** A report with images (publish_pr_artifact) is labelled by its name, not as a reply. */
export const Report: Story = {
  args: {
    detail: detailOf([
      write({
        id: "w3",
        kind: "artifact",
        targetId: "New settings page",
        body: "![shot](/api/v1/workitems/wi-1/attachments/1)",
        path: null,
        line: null,
      }),
    ]),
  },
  play: async ({ canvasElement }) => {
    await expect(within(canvasElement).getByText(/Report: New settings page/)).toBeTruthy();
  },
};

/** PR comments = Ask: a write waiting for a person is a request card in the thread, not queued here. */
export const AwaitingApproval: Story = {
  args: {
    detail: detailOf([write({ requestId: "req-1", requestState: "pending" })]),
  },
  play: async ({ canvasElement }) => {
    await expect(within(canvasElement).queryByRole("button")).toBeNull();
  },
};

export const ApprovedAndReleased: Story = {
  args: {
    detail: detailOf([write({ requestId: "req-1", requestState: "approved" })]),
  },
  play: async ({ canvasElement }) => {
    await expect(
      within(canvasElement).getByText("Approved, will be sent at the PR node's next visit"),
    ).toBeVisible();
  },
};

export const Mixed: Story = {
  args: {
    detail: detailOf([
      write({ requestId: "req-1", requestState: "approved" }),
      write({ id: "w2", requestId: "req-2", requestState: "pending", body: "A second answer." }),
    ]),
  },
};

/** PR comments = Ask, before the PR node has made the request: nothing to decide yet, but it can be dropped. */
export const HeldForARequest: Story = {
  args: {
    detail: detailOf([write({ held: true, requestId: null, requestState: null })]),
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByText("Waiting for a request")).toBeVisible();
    await expect(canvas.getByRole("button", { name: "Drop" })).toBeVisible();
    await expect(canvas.queryByText(/Sent when the PR node next runs/)).toBeNull();
  },
};
