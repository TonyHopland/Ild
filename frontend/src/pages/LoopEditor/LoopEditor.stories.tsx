import type { Decorator, Meta, StoryObj } from "@storybook/react-vite";
import { Navigate, Route, Routes } from "react-router";
import { expect, spyOn, userEvent, waitFor, within } from "storybook/test";
import LoopEditor from "./index";
import { aiProviderService, globalVariableService, loopTemplateService } from "../../services/auth";
import { templateToNodes, nodesToLoopNodes } from "../../utils/loopGraphConverter";
import { tidyUp } from "../../utils/autoLayout";
import { templateToEdges } from "../../utils/loopGraphConverter";
import { EdgeType, NodeType, RecoveryPolicy, type LoopNode, type LoopTemplate } from "../../types";

type Group = { id: string; name: string; collapsed: boolean };

const SIZE = { x: 270, y: 130 };

/** A loop of `names` laid out in rows of three from (x0, y0), each in `group` when given. */
function lane(
  type: NodeType,
  names: string[],
  x0: number,
  y0: number,
  group?: Group,
  prompt = true,
): LoopNode[] {
  return names.map((label, index) => ({
    id: label.toLowerCase().replace(/\W+/g, "-"),
    type,
    label,
    config: {
      ...(prompt ? { prompt: `${label}: what the agent is told to do.` } : {}),
      __pos: { x: x0 + (index % 3) * SIZE.x, y: y0 + Math.floor(index / 3) * SIZE.y },
      ...(group ? { __group: group } : {}),
    },
  }));
}

function sampleLoop(collapsed: boolean): LoopTemplate {
  const triage = { id: "triage", name: "Triage", collapsed };
  const plan = { id: "plan", name: "Plan", collapsed };
  const develop = { id: "develop", name: "Develop", collapsed };
  const summarize = { id: "summarize", name: "Summarize", collapsed };
  const feedback = { id: "feedback", name: "PR feedback", collapsed };
  const retro = { id: "retro", name: "Retro", collapsed };
  const nodes: LoopNode[] = [
    ...lane(NodeType.Start, ["Start"], 0, 160, undefined, false),
    ...lane(NodeType.AI, ["Triage", "Ask Human"], 400, 0, triage),
    ...lane(NodeType.AI, ["Plan", "Save Plan", "Plan Questions"], 400, 400, plan),
    ...lane(NodeType.AI, ["Develop", "Check", "Review", "Develop Retry"], 1400, 0, develop),
    ...lane(
      NodeType.Prompt,
      ["Summarize", "Summary Saved", "Write PR Description"],
      1400,
      520,
      summarize,
    ),
    ...lane(NodeType.PR, ["Pull Request", "PR Feedback", "PR Failed"], 2400, 0, feedback),
    ...lane(NodeType.AI, ["Retro", "Retro Decision"], 2400, 520, retro),
    ...lane(NodeType.Cleanup, ["Done"], 3300, 160, undefined, false),
  ];
  const ids = new Map(nodes.map((node) => [node.label, node.id]));
  const link = (from: string, to: string, n: number) => ({
    id: `e-${n}`,
    sourceNodeId: ids.get(from)!,
    targetNodeId: ids.get(to)!,
    edgeType: EdgeType.OnSuccess,
  });
  const chain = [
    ["Start", "Triage"],
    ["Triage", "Plan"],
    ["Plan", "Save Plan"],
    ["Save Plan", "Develop"],
    ["Develop", "Check"],
    ["Check", "Review"],
    ["Review", "Summarize"],
    ["Summarize", "Summary Saved"],
    ["Summary Saved", "Write PR Description"],
    ["Write PR Description", "Pull Request"],
    ["Pull Request", "PR Feedback"],
    ["PR Feedback", "Retro"],
    ["Retro", "Retro Decision"],
    ["Retro Decision", "Done"],
  ];
  const edges = chain.map(([from, to], index) => link(from, to, index));
  // Laid out as the editor's Tidy up would, so the collapsed loop is as compact as a saved one.
  const tidy = nodesToLoopNodes(tidyUp(templateToNodes({ nodes }), templateToEdges({ edges })));
  return {
    id: "tpl-1",
    name: "Develop",
    description: "",
    version: 7,
    recoveryPolicy: RecoveryPolicy.AutoResume,
    nodes: tidy,
    edges,
    createdAt: "2026-01-01T00:00:00Z",
    updatedAt: "2026-01-01T00:00:00Z",
    isArchived: false,
  };
}

const other: LoopTemplate = {
  ...sampleLoop(false),
  id: "tpl-2",
  name: "Prototype",
  version: 2,
  nodes: sampleLoop(false).nodes.slice(0, 3),
  edges: [],
};

/** The editor at /loop-editor/tpl-1, as the app routes it. */
const atTheLoop: Decorator = (Story) => (
  <Routes>
    <Route path="/" element={<Navigate to="/loop-editor/tpl-1" replace />} />
    <Route path="/loop-editor/:templateId?" element={<Story />} />
  </Routes>
);

const withLoop = (collapsed: boolean) => () => {
  spyOn(loopTemplateService, "getAll").mockResolvedValue([sampleLoop(collapsed), other]);
  spyOn(loopTemplateService, "getNodeOutputs").mockResolvedValue({});
  spyOn(aiProviderService, "getAll").mockResolvedValue([]);
  spyOn(globalVariableService, "getAll").mockResolvedValue([]);
};

const meta = {
  title: "Loop editor/Editor",
  component: LoopEditor,
  decorators: [atTheLoop],
  parameters: { layout: "fullscreen" },
} satisfies Meta<typeof LoopEditor>;
export default meta;
type Story = StoryObj<typeof meta>;

const canvasOf = (root: HTMLElement) => root.querySelector<HTMLElement>(".loop-canvas-container")!;
const shownNodes = (root: HTMLElement) =>
  [...root.querySelectorAll<HTMLElement>(".react-flow__node")].map((node) => node.dataset.id);

/** The Develop-sized loop with its sections collapsed: its sections as boxes in a readable size. */
export const SectionsCollapsed: Story = {
  beforeEach: withLoop(true),
  play: async ({ canvasElement }) => {
    const page = within(canvasElement);
    await page.findByTestId("loop-group-triage", {}, { timeout: 10000 });
    const canvas = canvasOf(canvasElement);

    await waitFor(
      () => {
        const bounds = canvas.getBoundingClientRect();
        const boxes = [...canvasElement.querySelectorAll<HTMLElement>(".loop-group")];
        if (boxes.length !== 6) throw new Error(`${boxes.length} boxes, not 6`);
        for (const box of boxes) {
          const rect = box.getBoundingClientRect();
          const inside =
            rect.left >= bounds.left &&
            rect.right <= bounds.right &&
            rect.top >= bounds.top &&
            rect.bottom <= bounds.bottom;
          if (!inside) throw new Error("a box lies outside the canvas");
          // At a normal zoom the name is readable.
          if (rect.height < 30) throw new Error(`a box is only ${rect.height}px high`);
        }
      },
      { timeout: 5000 },
    );
    // The members are hidden, and the sections are drawn as boxes.
    await expect(shownNodes(canvasElement)).not.toContain("develop");
    await expect(page.getByRole("button", { name: "Save" })).toBeVisible();
  },
};

/** Expanding a section shows its nodes in a frame; collapsing it again hides them. */
export const SectionExpanded: Story = {
  beforeEach: withLoop(true),
  play: async ({ canvasElement }) => {
    const page = within(canvasElement);
    await page.findByTestId("loop-group-plan", {}, { timeout: 10000 });
    await expect(shownNodes(canvasElement)).not.toContain("save-plan");

    await userEvent.click(page.getByRole("button", { name: "Expand group Plan" }));
    await waitFor(() => expect(shownNodes(canvasElement)).toContain("save-plan"));
    await expect(page.getByTestId("loop-group-plan")).toHaveClass("loop-group-expanded");

    await userEvent.click(page.getByRole("button", { name: "Collapse group Plan" }));
    await waitFor(() => expect(shownNodes(canvasElement)).not.toContain("save-plan"));
  },
};

/** Every section open: frames around their nodes. */
export const SectionsExpanded: Story = {
  beforeEach: withLoop(false),
  play: async ({ canvasElement }) => {
    const page = within(canvasElement);
    await page.findByTestId("loop-group-develop", {}, { timeout: 10000 });
    await expect(canvasElement.querySelectorAll(".loop-group-expanded")).toHaveLength(6);
    await waitFor(() => expect(shownNodes(canvasElement)).toContain("develop-retry"));
  },
};

/** Ctrl+F opens the find box; a prompt text finds a node and opens the section it is in. */
export const FindingANode: Story = {
  beforeEach: withLoop(true),
  play: async ({ canvasElement }) => {
    const page = within(canvasElement);
    await page.findByTestId("loop-group-develop", {}, { timeout: 10000 });
    await userEvent.keyboard("{Control>}f{/Control}");

    const box = await page.findByRole("searchbox", { name: "Find a node" });
    await userEvent.type(box, "Develop Retry: what the agent");
    await expect(await page.findByText("1 of 1")).toBeVisible();
    // Typing only points at the hit; the group stays shut until Enter.
    await expect(page.getByTestId("loop-group-develop")).toHaveClass("loop-group-collapsed");
    await userEvent.keyboard("{Enter}");
    await waitFor(() => expect(shownNodes(canvasElement)).toContain("develop-retry"));
    await expect(page.getByTestId("loop-group-develop")).toHaveClass("loop-group-expanded");

    await userEvent.clear(box);
    await userEvent.type(box, "zzz");
    await expect(await page.findByText("No match")).toBeVisible();
  },
};

/** Two nodes picked with Ctrl+click are framed in a group the author names. */
export const GroupingTheSelection: Story = {
  beforeEach: withLoop(false),
  play: async ({ canvasElement }) => {
    const page = within(canvasElement);
    await page.findByTestId("loop-group-develop", {}, { timeout: 10000 });
    // Start and Done belong to no group.
    await userEvent.keyboard("{Control>}");
    for (const id of ["start", "done"]) {
      await userEvent.click(canvasElement.querySelector(`.react-flow__node[data-id="${id}"]`)!);
    }
    await userEvent.keyboard("{/Control}");
    await userEvent.click(page.getByRole("button", { name: "Group" }));
    await expect(
      page.getByRole("textbox", { name: "Group name" }).closest("form"),
    ).toHaveTextContent("2 nodes");
    await userEvent.type(page.getByRole("textbox", { name: "Group name" }), "Ends");
    await userEvent.click(page.getByRole("button", { name: "Create group" }));
    await expect(await page.findByText("Ends")).toBeVisible();
  },
};

/** With nothing selected, Group says how to select, below the toolbar. */
export const GroupingWithNothingSelected: Story = {
  beforeEach: withLoop(false),
  play: async ({ canvasElement }) => {
    const page = within(canvasElement);
    await page.findByTestId("loop-group-develop", {}, { timeout: 10000 });
    const group = page.getByRole("button", { name: "Group" });
    const before = group.getBoundingClientRect();
    await userEvent.click(group);
    const message = await page.findByRole("status");
    await expect(message).toHaveTextContent("Shift+click the nodes you want to group");
    await expect(group.getBoundingClientRect().toJSON()).toEqual(before.toJSON());
    await expect(message.getBoundingClientRect().top).toBeGreaterThan(before.bottom);
  },
};

/** Tidy up lays the graph out; Undo puts the nodes back. */
export const TidyUpAndUndo: Story = {
  beforeEach: withLoop(false),
  play: async ({ canvasElement }) => {
    const page = within(canvasElement);
    await page.findByTestId("loop-group-develop", {}, { timeout: 10000 });
    const at = () =>
      canvasElement.querySelector<HTMLElement>('.react-flow__node[data-id="done"]')!.style
        .transform;
    // React Flow hides a node until it has measured it. Before that, Tidy up would
    // lay out by the same default sizes as the fixture, and move nothing.
    await waitFor(() => {
      for (const node of canvasElement.querySelectorAll<HTMLElement>(".react-flow__node")) {
        if (node.style.visibility === "hidden") throw new Error("a node is not measured yet");
      }
    });
    const before = at();
    await userEvent.click(page.getByRole("button", { name: "Tidy up" }));
    await waitFor(() => expect(at()).not.toBe(before));
    await userEvent.click(page.getByRole("button", { name: "Undo layout" }));
    await waitFor(() => expect(at()).toBe(before));
  },
};

/** The header holds the name, version, state and Save; Archive, Clone and Versions wait in the ••• menu. */
export const HeaderAndLoopsList: Story = {
  beforeEach: withLoop(true),
  play: async ({ canvasElement }) => {
    const page = within(canvasElement);
    await page.findByTestId("loop-group-develop", {}, { timeout: 10000 });
    const header = within(canvasElement.querySelector<HTMLElement>(".loop-editor-header")!);
    await expect(header.getByText("Develop")).toBeVisible();
    await expect(header.getByText("v7")).toBeVisible();
    await expect(header.getByText("Saved")).toBeVisible();
    await expect(header.getByRole("button", { name: "Save" })).toBeVisible();
    await expect(header.getByRole("button", { name: "Versions" })).toBeVisible();

    await expect(page.queryByRole("button", { name: "Archive" })).toBeNull();
    await userEvent.click(page.getByRole("button", { name: "Actions for Prototype" }));
    await expect(await page.findByRole("menuitem", { name: "Archive" })).toBeVisible();
    await expect(page.getByRole("menuitem", { name: "Clone" })).toBeVisible();
    await expect(page.getByRole("menuitem", { name: "Versions" })).toBeVisible();
  },
};
