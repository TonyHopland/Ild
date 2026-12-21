import type { Decorator, Meta, StoryObj } from "@storybook/react-vite";
import { expect, spyOn, userEvent, within } from "storybook/test";
import NeedsYou from "./index";
import {
  aiProviderService,
  loopRunService,
  loopTemplateService,
  repositoryService,
  workItemService,
} from "../../services/auth";
import { requestService } from "../../services/requests";
import {
  EdgeType,
  LoopRunNodeStatus,
  LoopRunStatus,
  NodeType,
  WorkItemStatus,
  type LoopNode,
  type LoopNodeEdge,
  type LoopRun,
  type LoopRunNode,
  type RunConversationMessage,
  type WorkItem,
} from "../../types";

const TEMPLATE = { loopTemplateId: "tmpl-1", templateVersion: 4 };
const NOW = Date.now();
const AGO = (minutes: number) => new Date(NOW - minutes * 60_000).toISOString();

const node = (id: string, label: string, type = NodeType.AI, config = {}): LoopNode => ({
  id,
  label,
  type,
  config,
});
const edge = (
  id: string,
  from: string,
  to: string,
  edgeType: EdgeType,
  name?: string,
): LoopNodeEdge => ({ id, sourceNodeId: from, targetNodeId: to, edgeType, name });

const graph = (review: LoopNode) => ({
  nodes: [node("triage", "Triage"), node("plan", "Plan"), review, node("develop", "Develop")],
  edges: [
    edge("e1", "triage", "plan", EdgeType.OnSuccess),
    edge("e2", "plan", "review", EdgeType.OnSuccess),
    edge("e3", "review", "develop", EdgeType.OnSuccess),
    edge("e4", "review", "plan", EdgeType.Custom, "Needs Work"),
  ],
});

const reviewNode = node("review", "Review Proposal", NodeType.Human, {
  outputs: [{ name: "OnSuccess", default: true }, { name: "Needs Work" }],
});

const visited = (...labels: string[]): LoopRunNode[] =>
  labels.map((label, i) => ({
    id: `rn-${i}`,
    nodeId: label.toLowerCase().split(" ")[0],
    nodeLabel: label,
    status: LoopRunNodeStatus.Succeeded,
    effectiveInput: null,
    output: null,
    error: null,
    startedAt: AGO(60 - i * 5),
    completedAt: AGO(58 - i * 5),
    executionCount: 1,
  }));

function item(id: string, overrides: Partial<WorkItem> = {}): WorkItem {
  return {
    id,
    title: `Proposal ${id}`,
    status: WorkItemStatus.HumanFeedback,
    repositoryId: "repo-1",
    createdAt: AGO(120),
    statusReasonAt: AGO(12),
    humanFeedbackReason: "Human Input Needed",
    humanFeedbackActions: "OnSuccess,Needs Work,OnFailure",
    currentLoopRunId: `run-${id}`,
    latestLoopRunId: `run-${id}`,
    branchName: `ild/wi-${id}`,
    worktreePath: "/work/tree",
    previewState: "stopped",
    ...overrides,
  } as WorkItem;
}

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
  });
  spyOn(loopTemplateService, "getEvery").mockResolvedValue([
    { id: TEMPLATE.loopTemplateId, name: "Feature loop" },
  ] as never);
  spyOn(aiProviderService, "getAll").mockResolvedValue([]);
  spyOn(workItemService, "getRuns").mockResolvedValue([]);
  spyOn(workItemService, "getDependencies").mockResolvedValue([]);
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
    await expect(await canvas.findByText("Nothing is waiting for you.")).toBeVisible();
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
    await expect(approve).toHaveAccessibleDescription("→ continues to Develop");
    await expect(inDetail.getByRole("button", { name: "Needs Work" })).toHaveAccessibleDescription(
      "→ back to Plan",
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
    const merge = await canvas.findByRole("button", { name: "Merge" });
    await expect(merge).toHaveAccessibleDescription("→ continues to Develop");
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
          currentNodeLabel: "Develop",
        }),
      ],
      runs: {
        "95": {
          status: LoopRunStatus.Failed,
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
