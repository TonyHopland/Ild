import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, spyOn, userEvent, within } from "storybook/test";
import "./workitem-v2.css";
import EditPanel from "./EditPanel";
import type { WorkItemDetail } from "./useWorkItemDetail";
import { workItemService } from "../../services/auth";
import {
  AiProviderOverrideMode,
  WorkItemStatus,
  type LoopTemplate,
  type Repository,
  type WorkItem,
} from "../../types";

const repository = { id: "repo-1", name: "example-web" } as Repository;

const loop = (name: string) =>
  ({ id: name, name, description: `The ${name.toLowerCase()}`, isArchived: false }) as LoopTemplate;

const detail = {
  repositories: [repository],
  repositoriesLoaded: true,
  templates: [loop("Feature loop"), loop("Docs loop")],
  templatesLoaded: true,
  aiAgents: [],
  whileBusy: async <T,>(act: () => Promise<T>) => act(),
  editAttachments: {
    staged: [],
    limits: null,
    stagingError: null,
    uploading: false,
    add: () => {},
    remove: () => {},
    hasPending: () => false,
    handlePaste: () => {},
  },
} as unknown as WorkItemDetail;

const workItem = {
  id: "wi-1",
  title: "Add the export button",
  description: "Export every row of the table.\n\n".repeat(60),
  status: WorkItemStatus.Backlog,
  tags: ["Feature loop", "frontend"],
  repositoryId: repository.id,
} as WorkItem;

const meta = {
  title: "WorkItem/EditPanel",
  component: EditPanel,
  args: { workItem: null, detail, onSave: () => {}, onDone: () => {} },
  render: (args) => (
    <div className="wiv2-body" style={{ height: "90vh" }}>
      <EditPanel {...args} />
    </div>
  ),
  beforeEach: () => {
    spyOn(workItemService, "getTagSuggestions").mockResolvedValue(["frontend", "urgent"]);
    spyOn(workItemService, "getPage").mockResolvedValue({ items: [], total: 0 });
  },
} satisfies Meta<typeof EditPanel>;

export default meta;
type Story = StoryObj<typeof meta>;

const parts = (canvasElement: HTMLElement) => {
  const rect = (selector: string) =>
    canvasElement.querySelector<HTMLElement>(selector)!.getBoundingClientRect();
  return {
    main: rect(".wiv2-overview-main"),
    aside: rect(".wiv2-overview-aside"),
    footer: rect(".wiv2-footer"),
    picker: () => rect(".loop-picker"),
    textarea: canvasElement.querySelector("textarea")!,
  };
};

const sideBySide: Story["play"] = async ({ canvasElement }) => {
  await within(canvasElement).findByRole("radio", { name: /Docs loop/ });
  const { main, aside, textarea } = parts(canvasElement);
  await expect(aside.left).toBeGreaterThanOrEqual(main.right);
  await expect(aside.width).toBe(320);
  await expect(textarea.getBoundingClientRect().height).toBeGreaterThanOrEqual(150);
};

export const New: Story = {
  globals: { viewport: { value: "desktop" } },
  parameters: {
    viewport: {
      options: { desktop: { name: "Desktop", styles: { width: "1440px", height: "900px" } } },
    },
  },
  play: sideBySide,
};

/** A long description scrolls inside its box instead of pushing the loop picker away. */
export const Edit: Story = {
  ...New,
  args: { workItem, onRequestDelete: () => {} },
  play: async (context) => {
    await sideBySide(context);
    const { textarea, picker, footer } = parts(context.canvasElement);
    await expect(picker().bottom).toBeLessThanOrEqual(footer.top);
    await expect(textarea.scrollHeight).toBeGreaterThan(textarea.clientHeight);
  },
};

/** One column, in the order main then right column, with the buttons on the screen. */
export const Narrow: Story = {
  globals: { viewport: { value: "phone" } },
  parameters: {
    viewport: {
      options: { phone: { name: "Phone", styles: { width: "390px", height: "844px" } } },
    },
  },
  play: async ({ canvasElement }) => {
    const { main, aside } = parts(canvasElement);
    await expect(aside.top).toBeGreaterThanOrEqual(main.bottom);
    for (const button of canvasElement.querySelectorAll(".wiv2-footer button")) {
      const box = button.getBoundingClientRect();
      await expect(box.left).toBeGreaterThanOrEqual(0);
      await expect(box.right).toBeLessThanOrEqual(window.innerWidth);
    }
  },
};

/** The item names a repository this ILD does not have, so leaving the field alone keeps it. */
export const RepositoryNotOnThisIld: Story = {
  args: {
    workItem: {
      ...workItem,
      repositoryId: null,
      repositoryAddress: "dev.azure.com/example-org/a-project-with-a-long-name/example-web",
    },
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByLabelText("Repository")).toBeValid();
    const address = canvas.getByText(/^dev\.azure\.com/);
    await expect(address).toBeVisible();
    const aside = canvasElement.querySelector(".wiv2-overview-aside")!;
    await expect(address.getBoundingClientRect().right).toBeLessThanOrEqual(
      aside.getBoundingClientRect().right,
    );
  },
};

/** The item has a loop and an AI agent of another ILD; both are shown and stay unless another is picked. */
export const LoopAndAgentNotOnThisIld: Story = {
  ...New,
  args: {
    workItem: {
      ...workItem,
      status: WorkItemStatus.Ready,
      description: "",
      tags: ["Fast", "frontend"],
      loopName: "Fast",
      aiProviderOverride: AiProviderOverrideMode.OverrideAll,
      aiProviderOverrideId: null,
      agentName: "Max",
    },
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByRole("radio", { name: /Fast \(not on this ILD\)/ })).toBeChecked();
    await expect(canvas.getByLabelText("Agent")).toHaveDisplayValue("Max (not on this ILD)");
  },
};

/** The item targets an agent that no ILD has named yet. */
export const AgentWithoutAName: Story = {
  ...New,
  args: {
    workItem: {
      ...workItem,
      description: "",
      aiProviderOverride: AiProviderOverrideMode.OverrideAll,
      aiProviderOverrideId: null,
      agentIsMissing: true,
    },
  },
  play: async ({ canvasElement }) => {
    await expect(within(canvasElement).getByLabelText("Agent")).toHaveDisplayValue(
      "An agent this ILD does not have",
    );
  },
};

/** An existing branch is warned about under Branch name, and both folds open inside the column. */
export const ExistingBranchWithFoldsOpen: Story = {
  ...New,
  args: {
    workItem: null,
    detail: { ...detail, repositories: [repository] } as WorkItemDetail,
  },
  beforeEach: () => {
    spyOn(workItemService, "getTagSuggestions").mockResolvedValue([]);
    spyOn(workItemService, "getPage").mockResolvedValue({ items: [], total: 0 });
    spyOn(workItemService, "checkBranchName").mockResolvedValue({
      error: null,
      warning: null,
      state: "existing",
      baseBranch: "main",
    });
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await userEvent.selectOptions(canvas.getByLabelText("Repository"), repository.id);
    await userEvent.type(canvas.getByLabelText("Branch name (optional)"), "feature/export");
    await expect(await canvas.findByText(/runs continue it/)).toBeVisible();
    await userEvent.click(canvas.getByText("Permissions: repository defaults"));
    await userEvent.click(canvas.getByText(/^Overrides:/));
    await expect(canvas.getByLabelText("Base branch (optional)")).toBeVisible();
    const aside = canvasElement.querySelector<HTMLElement>(".wiv2-overview-aside")!;
    const right = aside.getBoundingClientRect().right;
    for (const fold of canvasElement.querySelectorAll(".wiv2-edit-advanced")) {
      await expect(fold.getBoundingClientRect().right).toBeLessThanOrEqual(right);
      await expect(fold.scrollWidth).toBeLessThanOrEqual(fold.clientWidth);
    }
  },
};
