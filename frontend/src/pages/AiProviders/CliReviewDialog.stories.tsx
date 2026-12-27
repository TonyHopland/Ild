import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, fn, within } from "storybook/test";
import type { CliReview } from "../../types";
import CliReviewDialog from "./CliReviewDialog";

const unchanged: CliReview = {
  id: "r1",
  error: null,
  changes: [],
  notKept: [],
  warnings: [],
  hasChanges: false,
};

const changes: CliReview = {
  ...unchanged,
  hasChanges: true,
  changes: [
    { path: "model", change: "changed", old: "sonnet", new: "opus" },
    {
      path: "mcpServers.docs",
      change: "added",
      old: null,
      new: '{\n  "command": "npx",\n  "args": ["-y", "@example/docs-mcp-server-with-a-rather-long-package-name@latest"],\n  "env": {\n    "DOCS_TOKEN": "••••"\n  }\n}',
    },
    { path: "permissions.defaultMode", change: "removed", old: "plan", new: null },
  ],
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
    const [model, added, removed] = canvas.getAllByRole("listitem");
    await expect(model).toHaveTextContent(/model changed\s*Old\s*sonnet\s*New\s*opus/);
    await expect(added).not.toHaveTextContent("Old");
    await expect(removed).toHaveTextContent(/removed\s*Old\s*plan/);
    await expect(removed).not.toHaveTextContent("New");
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
  args: {
    review: {
      ...unchanged,
      notKept: [
        {
          name: ".claude/skills/review",
          reason: "installed files are not copied into runs",
          value: null,
        },
        {
          name: "provider 'other'",
          reason: "it belongs to another provider than the one set in ILD",
          value: '{\n  "models": {\n    "a-model": {}\n  }\n}',
        },
      ],
    },
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByRole("heading", { name: "Not kept" })).toBeVisible();
    await expect(canvas.getByText(".claude/skills/review")).toBeVisible();
    await expect(canvas.getByText(/a-model/)).toBeVisible();
    // Something did change, though none of it can be saved.
    await expect(canvas.queryByText("Nothing changed.")).toBeNull();
    await expect(canvas.queryByRole("button", { name: "Save" })).toBeNull();
    await fitsWidth(canvasElement.querySelector(".modal-content")!);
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
