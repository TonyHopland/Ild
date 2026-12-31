import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, spyOn, userEvent, within } from "storybook/test";
import "./workitem-v2.css";
import FilesPanel from "./FilesPanel";
import { workItemService } from "../../services/auth";
import { WorkItemStatus, type WorkItem, type WorktreeFileContent } from "../../types";

const workItem = {
  id: "wi-1",
  status: WorkItemStatus.HumanFeedback,
  worktreePath: "/work/tree",
} as WorkItem;

const code = `export function total(rows: Row[]): number {
  let sum = 0;
  for (const row of rows) {
    // A refunded row counts against the total, and this comment is long enough to scroll sideways on a narrow screen.
    sum += row.refunded ? -row.amount : row.amount;
  }
  return sum;
}
`;

/** Stubs a worktree holding one changed file. */
const file = (content: Partial<WorktreeFileContent>) => () => {
  spyOn(workItemService, "getFileCommits").mockResolvedValue({ baseSha: null, commits: [] });
  spyOn(workItemService, "getFiles").mockResolvedValue({
    worktreePath: "/work/tree",
    files: [{ path: "total.ts", changeStatus: "modified" }],
  });
  spyOn(workItemService, "getFileContent").mockResolvedValue({
    path: "total.ts",
    changeStatus: "modified",
    content: code,
    diff: null,
    isBinary: false,
    imageMimeType: null,
    imageBase64: null,
    ...content,
  });
};

const open: Story["play"] = async ({ canvasElement }) => {
  await userEvent.click(await within(canvasElement).findByRole("button", { name: /total\.ts/ }));
  await within(canvasElement).findByRole("button", { name: "Edit" });
};

const meta = {
  title: "WorkItem/FilesPanel",
  component: FilesPanel,
  args: { workItem },
  render: (args) => (
    // The dialog's surface, which the editor's line numbers take as their own.
    <div style={{ height: "24rem", background: "var(--surface)" }}>
      <FilesPanel {...args} />
    </div>
  ),
} satisfies Meta<typeof FilesPanel>;

export default meta;
type Story = StoryObj<typeof meta>;

export const ChangedLines: Story = {
  beforeEach: file({
    diff: `@@ -1,8 +1,8 @@
 export function total(rows: Row[]): number {
   let sum = 0;
   for (const row of rows) {
-    sum += row.amount;
+    // A refunded row counts against the total, and this comment is long enough to scroll sideways on a narrow screen.
+    sum += row.refunded ? -row.amount : row.amount;
   }
   return sum;
 }
`,
  }),
  play: async (context) => {
    await open(context);
    const rows = context.canvasElement.querySelectorAll(".wiv2-code-added");
    await expect(rows).toHaveLength(2);
    // The tint reaches the end of the longest line, past the edge of the pane.
    const pane = context.canvasElement.querySelector(".wiv2-files-content")!;
    await expect(rows[1].getBoundingClientRect().width).toBeGreaterThanOrEqual(
      pane.scrollWidth - 1,
    );
    // With Wrap on it covers the pane, over every visual row of the line.
    await userEvent.click(within(context.canvasElement).getByRole("checkbox", { name: "Wrap" }));
    await expect(rows[1].getBoundingClientRect().width).toBeCloseTo(pane.clientWidth, 0);
  },
};

export const RemovedLinesOnly: Story = {
  beforeEach: file({
    diff: `@@ -1,4 +1,3 @@
 export function total(rows: Row[]): number {
   let sum = 0;
-  let count = 0;
   for (const row of rows) {
`,
  }),
  play: async (context) => {
    await open(context);
    await expect(context.canvasElement.querySelectorAll(".wiv2-code-removed-above")).toHaveLength(
      1,
    );
  },
};

export const ChangedSinceTheSelectedCommits: Story = {
  beforeEach: file({ diff: "@@ -1 +1 @@\n-const a = 1;\n+const a = 2;\n" }),
  play: async (context) => {
    await open(context);
    await expect(
      within(context.canvasElement).getByText(/changed since the selected commits/),
    ).toBeVisible();
  },
};

export const Editing: Story = {
  beforeEach: file({}),
  play: async (context) => {
    await open(context);
    const canvas = within(context.canvasElement);
    await userEvent.click(canvas.getByRole("button", { name: "Edit" }));
    await expect(context.canvasElement.querySelector(".wiv2-code-editor-gutter")).toHaveTextContent(
      "1 2 3 4 5 6 7 8 9",
    );
  },
};
