import type { Decorator, Meta, StoryObj } from "@storybook/react-vite";
import { expect, spyOn, userEvent, within } from "storybook/test";
import NeedsYou from "./index";
import {
  aiAgentService,
  loopRunService,
  loopTemplateService,
  repositoryService,
  workItemService,
} from "../../services/auth";
import { requestService } from "../../services/requests";
import {
  LoopRunNodeStatus,
  LoopRunStatus,
  NodeType,
  type LoopNode,
  type LoopRun,
  type RunConversationMessage,
  type WorkItem,
} from "../../types";
import { heldBy, lapsedFrom } from "../../test-fixtures/claims";
import {
  AGO,
  graph,
  item,
  node,
  reviewNode,
  TEMPLATE,
  visited,
} from "../../test-fixtures/needsYou";

/** What an item without a run on this ILD lacks. */
const AWAY = {
  currentLoopRunId: null,
  latestLoopRunId: null,
  humanFeedbackReason: null,
  humanFeedbackActions: null,
  worktreePath: null,
};

interface Staged {
  items: WorkItem[];
  /** The run each item is parked on, by item id. */
  runs?: Record<string, Partial<LoopRun>>;
  review?: LoopNode;
  prompt?: string;
  message?: string;
}

/** Stands in for the server: what is waiting, and the run, loop and conversation of each parked item. */
function stage({ items, runs = {}, review = reviewNode, prompt, message }: Staged) {
  const runOf = (itemId: string): LoopRun =>
    ({
      id: `run-${itemId}`,
      workItemId: itemId,
      ...TEMPLATE,
      status: LoopRunStatus.WaitingHuman,
      currentNodeId: review.id,
      waitingRunNodeId: "rn-waiting",
      isPaused: false,
      nodeExecutionCount: 3,
      startedAt: AGO(48),
      completedAt: null,
      totalCostUsd: 0.42,
      nodes: visited("Triage", "Plan", "Review Proposal"),
      ...runs[itemId],
    }) as LoopRun;
  const messages: RunConversationMessage[] = message
    ? [
        {
          id: 1,
          runId: "run",
          runNodeId: null,
          role: "ai",
          name: "Planner",
          text: message,
          timestamp: AGO(13),
        },
      ]
    : [];
  spyOn(requestService, "list").mockResolvedValue([]);
  spyOn(workItemService, "getEveryInStatus").mockResolvedValue(items);
  spyOn(repositoryService, "getEvery").mockResolvedValue([
    { id: "repo-1", name: "ild-web" },
    { id: "repo-2", name: "ild-api" },
  ] as never);
  spyOn(loopRunService, "getById").mockImplementation(async (id) => runOf(id.replace("run-", "")));
  spyOn(loopRunService, "getEvents").mockResolvedValue({
    entries: prompt ? [{ id: 1, runId: "run", eventType: "NodeStarted", payload: prompt }] : [],
    nextCursor: 0,
    hasMore: false,
  } as never);
  spyOn(loopRunService, "getConversation").mockResolvedValue({
    runId: "run",
    messages,
    lastEventId: 1,
  });
  spyOn(loopRunService, "getChecks").mockRejectedValue(new Error("no checks"));
  spyOn(loopTemplateService, "getVersionGraph").mockResolvedValue(graph(review));
  spyOn(loopTemplateService, "getNodeOutputs").mockResolvedValue({
    Human: [{ name: "OnSuccess" }, { name: "OnFailure" }],
    PR: [{ name: "OnSuccess" }, { name: "OnFailure" }],
    AI: [{ name: "OnSuccess" }, { name: "OnFailure" }],
    Check: [{ name: "OnSuccess" }, { name: "OnFailure" }],
  });
  spyOn(loopTemplateService, "getEvery").mockResolvedValue([
    { id: TEMPLATE.loopTemplateId, name: "Feature loop" },
  ] as never);
  spyOn(aiAgentService, "getAll").mockResolvedValue([]);
  spyOn(workItemService, "getRuns").mockResolvedValue([]);
  spyOn(workItemService, "getDependencies").mockResolvedValue([]);
  spyOn(workItemService, "getDependents").mockResolvedValue([]);
  spyOn(workItemService, "getEvery").mockResolvedValue([]);
  spyOn(workItemService, "getTurnVariables").mockResolvedValue([]);
}

/** What `.app-main` gives a page: the room under the header, which the page fills and scrolls inside. */
const inTheApp: Decorator = (Story) => (
  <div style={{ height: "100vh", display: "flex", flexDirection: "column" }}>
    <main className="app-main" style={{ marginTop: 0 }}>
      <Story />
    </main>
  </div>
);

const meta = {
  title: "Pages/NeedsYou",
  component: NeedsYou,
  decorators: [inTheApp],
  parameters: { layout: "fullscreen" },
} satisfies Meta<typeof NeedsYou>;

export default meta;
type Story = StoryObj<typeof meta>;

/** The list and the detail keep inside the viewport, and each scrolls on its own. */
async function staysInsideTheViewport(canvasElement: HTMLElement) {
  const panes = canvasElement.querySelectorAll<HTMLElement>(
    ".needs-you-list .needs-you-scroll, .needs-you-detail .needs-you-scroll",
  );
  for (const pane of panes) {
    if (pane.offsetParent === null) continue;
    const box = pane.getBoundingClientRect();
    await expect(box.bottom).toBeLessThanOrEqual(window.innerHeight + 1);
    await expect(box.right).toBeLessThanOrEqual(window.innerWidth + 1);
    await expect(getComputedStyle(pane).overflowY).toBe("auto");
  }
  await expect(document.documentElement.scrollWidth).toBeLessThanOrEqual(window.innerWidth);
}

export const Empty: Story = {
  beforeEach: () => stage({ items: [] }),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByText("Nothing needs you right now")).toBeVisible();
    await expect(canvas.getByText("Select an item")).toBeVisible();
    await staysInsideTheViewport(canvasElement);
  },
};

export const LongReason: Story = {
  beforeEach: () =>
    stage({
      items: [
        item("98", {
          humanFeedbackReason: null,
          statusReason: `The run stopped: ${"the provider refused the request again. ".repeat(6)}`,
        }),
      ],
    }),
  play: async ({ canvasElement }) => {
    const row = await within(canvasElement).findByTestId("inbox-row");
    await expect(within(row).getByText("Waiting for you")).toBeVisible();
    const [reason, ...again] = within(row).getAllByText(/the provider refused/);
    await expect(again).toEqual([]);
    await expect(reason).toBeVisible();
    await expect(reason.scrollWidth).toBeLessThanOrEqual(reason.clientWidth);
    await expect(reason.scrollHeight).toBeLessThanOrEqual(reason.clientHeight + 1);
    await staysInsideTheViewport(canvasElement);
  },
};

export const Question: Story = {
  beforeEach: () =>
    stage({
      items: [
        item("92"),
        item("93", { title: "Another proposal", humanFeedbackReason: "Human Input Needed" }),
      ],
      prompt: "# Review the proposal\n\nShould the loop go on to Develop, or back to Plan?",
      message: "I drafted the plan and split it into three steps. **Is this the scope you want?**",
    }),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const detail = await canvas.findByRole("region", { name: /Proposal 92/ });
    const inDetail = within(detail);
    await expect(await inDetail.findByText(/Is this the scope you want/)).toBeVisible();
    const path = inDetail.getByLabelText("Where the run is");
    await expect(path.textContent).toContain("Triage");
    await expect(within(path).getByText("Review Proposal").tagName).toBe("STRONG");
    const approve = await inDetail.findByRole("button", { name: "Approve" });
    await expect(approve).toHaveClass("btn-primary");
    await expect(approve).toHaveAccessibleDescription("→ Develop");
    await expect(inDetail.getByRole("button", { name: "Needs Work" })).toHaveAccessibleDescription(
      "→ Plan",
    );
    await expect(inDetail.getByRole("button", { name: "Reject" })).toHaveAccessibleDescription(
      "→ run stops",
    );
    await expect(inDetail.getByRole("link", { name: "Files" })).toHaveAttribute(
      "href",
      "/taskboard/92?tab=files",
    );
    await userEvent.keyboard("j");
    await expect(
      await canvas.findByRole("region", { name: /Proposal 93|Another proposal/ }),
    ).toBeVisible();
    await staysInsideTheViewport(canvasElement);
  },
};

export const PrAwaitingMerge: Story = {
  beforeEach: () =>
    stage({
      items: [
        item("94", {
          title: "Tidy the request cards",
          humanFeedbackReason: "PR Awaiting Merge",
          humanFeedbackActions: "OnSuccess,OnFailure",
          prUrl: "https://forge.example/o/r/pull/7",
          prStatus: {
            state: "open",
            merged: false,
            mergeable: true,
            mergeableState: "clean",
            ci: "Passed",
            approved: true,
            changesRequested: false,
          },
        } as Partial<WorkItem>),
      ],
      review: node("review", "Open PR", NodeType.PR),
      prompt: "Pull request #7 is ready.",
    }),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByText("Open · CI passed · Approved")).toBeVisible();
    await expect(await canvas.findByRole("link", { name: "Open PR" })).toHaveAttribute(
      "href",
      "https://forge.example/o/r/pull/7",
    );
    const merge = await canvas.findByRole("button", { name: "Merge" });
    await expect(merge).toHaveAccessibleDescription("→ Develop");
    await staysInsideTheViewport(canvasElement);
  },
};

export const FailedNode: Story = {
  beforeEach: () =>
    stage({
      items: [
        item("95", {
          title: "Wire up the exporter",
          humanFeedbackReason: "Node Failed",
          humanFeedbackActions: null,
          currentNodeLabel: "Develop",
        }),
      ],
      runs: {
        "95": {
          status: LoopRunStatus.Failed,
          waitingRunNodeId: null,
          nodes: [
            ...visited("Triage", "Plan"),
            {
              ...visited("Develop")[0],
              id: "rn-failed",
              nodeId: "develop",
              status: LoopRunNodeStatus.Failed,
              error: "The build failed: 3 type errors.",
              startedAt: AGO(20),
            },
          ],
        },
      },
    }),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByText("Develop failed")).toBeVisible();
    await expect(await canvas.findByText(/3 type errors/)).toBeVisible();
    await staysInsideTheViewport(canvasElement);
  },
};

const checkReport =
  "The same checks (unit) failed again.\n\n- unit: failed\n    at Calc.Adds\n    Expected 3, got 2";

export const CheckStopped: Story = {
  beforeEach: () =>
    stage({
      items: [
        item("96", {
          title: "Round the totals",
          humanFeedbackReason: "Checks Failing Unchanged",
          currentNodeLabel: "Run checks",
        }),
      ],
      review: node("checks", "Run checks", NodeType.Check),
      runs: {
        "96": {
          nodes: [
            ...visited("Triage", "Plan"),
            {
              ...visited("Run checks")[0],
              id: "rn-waiting",
              nodeId: "checks",
              nodeType: NodeType.Check,
              status: LoopRunNodeStatus.WaitingHuman,
              output: checkReport,
              startedAt: AGO(20),
            },
          ],
        },
      },
    }),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByText(/Expected 3, got 2/)).toBeVisible();
    await expect(await canvas.findByRole("button", { name: "Approve" })).toBeVisible();
    await expect(canvas.getByRole("button", { name: "Reject" })).toBeVisible();
    await staysInsideTheViewport(canvasElement);
  },
};

/** A run parked on the node that failed, which is retried or resumed where it stopped. */
function stageParkedFailure(reason: string) {
  stage({
    items: [
      item("97", {
        title: "Wire up the exporter",
        humanFeedbackReason: reason,
        humanFeedbackActions: null,
        currentNodeLabel: "Develop",
      }),
    ],
    runs: {
      "97": {
        humanFeedbackReason: reason,
        currentNodeId: "develop",
        waitingRunNodeId: null,
        nodes: [
          ...visited("Triage", "Plan"),
          {
            ...visited("Develop")[0],
            id: "rn-failed",
            nodeId: "develop",
            nodeType: NodeType.AI,
            status: LoopRunNodeStatus.Failed,
            canResume: true,
            error: "The agent stopped before it finished.",
            startedAt: AGO(20),
          },
        ],
      },
    },
  });
}

export const ParkedFailedNode: Story = {
  beforeEach: () => stageParkedFailure("Node Failed"),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByText("“Develop” failed")).toBeVisible();
    await expect(canvas.getByRole("button", { name: "Retry node" })).toBeVisible();
    await expect(canvas.getByRole("button", { name: "Resume node" })).toBeVisible();
    await staysInsideTheViewport(canvasElement);
  },
};

export const OutOfMemory: Story = {
  beforeEach: () => stageParkedFailure("Out of Memory"),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByText("“Develop” ran out of memory")).toBeVisible();
    await userEvent.click(canvas.getByRole("button", { name: "Retry node" }));
    await expect(await canvas.findByText(/likely to run out of memory again/)).toBeVisible();
    await staysInsideTheViewport(canvasElement);
  },
};

const longText = Array.from(
  { length: 60 },
  (_, i) => `Paragraph ${i + 1}: the plan touches several modules and each one needs a decision.`,
).join("\n\n");

export const LongMessage: Story = {
  beforeEach: () =>
    stage({
      items: Array.from({ length: 14 }, (_, i) => item(String(100 + i))),
      prompt: longText,
      message: longText,
    }),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await canvas.findByRole("region", { name: /Proposal 100/ });
    const detailScroll = canvasElement.querySelector<HTMLElement>(
      ".needs-you-detail .needs-you-scroll",
    )!;
    const listScroll = canvasElement.querySelector<HTMLElement>(
      ".needs-you-list .needs-you-scroll",
    )!;
    for (const pane of [detailScroll, listScroll]) {
      await expect(pane.scrollHeight).toBeGreaterThan(pane.clientHeight);
      pane.scrollTop = pane.scrollHeight;
      await expect(pane.scrollTop).toBeGreaterThan(0);
    }
    await staysInsideTheViewport(canvasElement);
  },
};

export const Narrow: Story = {
  beforeEach: () =>
    stage({ items: [item("92"), item("93")], message: "Is this the scope you want?" }),
  globals: { viewport: { value: "phone", isRotated: false } },
  parameters: {
    viewport: {
      options: { phone: { name: "Phone", styles: { width: "390px", height: "844px" } } },
    },
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const rows = await canvas.findAllByTestId("inbox-row");
    await expect(canvas.queryByRole("region", { name: /Proposal/ })).toBeNull();
    await userEvent.click(rows[0]);
    const detail = await canvas.findByRole("region", { name: /Proposal 92/ });
    await expect(detail).toBeVisible();
    await staysInsideTheViewport(canvasElement);
    await userEvent.click(within(detail).getByRole("button", { name: /Back to the list/ }));
    await expect((await canvas.findAllByTestId("inbox-row"))[0]).toBeVisible();
  },
};

export const OnOtherIlds: Story = {
  beforeEach: () =>
    stage({
      items: [
        item("61", { ...AWAY, statusReason: "Human Input Needed", claim: lapsedFrom("Gaming PC") }),
        item("62", {
          ...AWAY,
          statusReason: "PR Awaiting Merge",
          claim: heldBy("Gaming PC", { url: "https://gaming.example" }),
        }),
      ],
    }),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByText("On other ILDs")).toBeVisible();
    await expect(await canvas.findByRole("button", { name: "Requeue" })).toBeVisible();
    await staysInsideTheViewport(canvasElement);
  },
};
