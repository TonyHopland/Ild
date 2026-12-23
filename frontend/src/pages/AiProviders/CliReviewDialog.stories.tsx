import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, fn, within } from "storybook/test";
import type { CliReview } from "../../types";
import CliReviewDialog from "./CliReviewDialog";

const unchanged: CliReview = {
  id: "r1",
  error: null,
  model: null,
  servers: [],
  config: [],
  notKept: [],
  warnings: [],
  hasChanges: false,
};

const changes: CliReview = {
  ...unchanged,
  hasChanges: true,
  model: { from: "sonnet", to: "opus" },
  servers: [
    {
      name: "docs",
      change: "added",
      command: "npx",
      args: ["-y", "@example/docs-mcp-server-with-a-rather-long-package-name@latest"],
      url: null,
      env: ["DOCS_TOKEN"],
      headers: [],
    },
    {
      name: "search",
      change: "changed",
      command: null,
      args: [],
      url: "https://search.example.com/mcp",
      env: [],
      headers: ["Authorization"],
    },
    {
      name: "old",
      change: "removed",
      command: null,
      args: [],
      url: null,
      env: [],
      headers: [],
    },
  ],
  config: [{ path: "theme", value: '"dark"' }],
};

const meta = {
  title: "Pages/AI Providers/CLI review",
  component: CliReviewDialog,
  args: { name: "Claude", review: changes, onSave: fn(), onDiscard: fn(), onClose: fn() },
} satisfies Meta<typeof CliReviewDialog>;

export default meta;
type Story = StoryObj<typeof meta>;

const fitsWidth = async (element: Element) => {
  await expect(element.scrollWidth).toBeLessThanOrEqual(element.clientWidth + 1);
};

export const Changes: Story = {
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByText("opus")).toBeVisible();
    await expect(canvas.getByText("Environment (values hidden): DOCS_TOKEN")).toBeVisible();
    await expect(canvas.getByRole("button", { name: "Save" })).toBeEnabled();
    await fitsWidth(canvasElement.querySelector(".modal-content")!);
  },
};

export const ChangesOnAPhone: Story = {
  ...Changes,
  globals: { viewport: { value: "phone" } },
  parameters: {
    viewport: {
      options: { phone: { name: "phone", styles: { width: "390px", height: "844px" } } },
    },
  },
};

export const NothingChanged: Story = {
  args: { review: unchanged },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByText("Nothing changed.")).toBeVisible();
    await expect(canvas.queryByRole("button", { name: "Save" })).toBeNull();
  },
};

export const ThingsNotKept: Story = {
  args: { review: { ...changes, notKept: ["hooks", ".claude/skills"] } },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByRole("heading", { name: "Not kept" })).toBeVisible();
    await expect(canvas.getByText(".claude/skills")).toBeVisible();
  },
};

export const CommandRunsDoNotHave: Story = {
  args: {
    review: {
      ...changes,
      warnings: [
        "Runs may not have 'docs-mcp', the command of MCP server 'docs': they use another container, so what was installed here is not there.",
      ],
    },
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByRole("list", { name: "Warnings" })).toHaveTextContent("docs-mcp");
  },
};
