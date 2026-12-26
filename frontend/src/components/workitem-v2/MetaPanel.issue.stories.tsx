import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, userEvent, within } from "storybook/test";
import { MetaPanel } from "./panels";
import { WorkItemStatus, type WorkItem } from "../../types";
import type { WorkItemDetail } from "./useWorkItemDetail";

const ISSUE = "https://github.example.test/o/r/issues/7";

const workItem = {
  id: "wi-1",
  title: "T",
  description: "",
  status: WorkItemStatus.Backlog,
  priority: 0,
  tags: [],
  repositoryId: "repo-a",
  prUrl: null,
  createdAt: "2025-01-01T00:00:00Z",
  startedAt: null,
  completedAt: null,
  currentLoopRunId: null,
  dependencyIds: [],
} as unknown as WorkItem;

function detailOf(handleLinkIssue: (url: string) => Promise<void>) {
  return {
    allWorkItems: [],
    currentRun: null,
    dependencies: [],
    dependents: [],
    editAttachments: { staged: [] },
    repositories: [],
    repositoriesLoaded: true,
    templates: [],
    handleLinkIssue,
  } as unknown as WorkItemDetail;
}

const meta = {
  title: "WorkItem/MetaPanel issue",
  component: MetaPanel,
  args: { workItem, detail: detailOf(async () => {}) },
} satisfies Meta<typeof MetaPanel>;

export default meta;
type Story = StoryObj<typeof meta>;

export const NoIssueLinked: Story = {
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByText("No issue linked")).toBeVisible();
    await expect(canvas.getByRole("button", { name: /Link issue/ })).toBeVisible();
  },
};

export const IssueLinked: Story = {
  args: { workItem: { ...workItem, issueUrl: ISSUE } as WorkItem },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByRole("link", { name: /issues\/7/ })).toBeVisible();
    await expect(canvas.getByRole("button", { name: "Change" })).toBeVisible();
    await expect(canvas.getByRole("button", { name: "Unlink" })).toBeVisible();
  },
};

export const RepositoryNotOnThisIld: Story = {
  args: {
    workItem: {
      ...workItem,
      repositoryId: null,
      repositoryAddress: "dev.azure.com/example-org/a-project-with-a-long-name/example-web",
    },
  },
  play: async ({ canvasElement }) => {
    await expect(within(canvasElement).getByText(/^dev\.azure\.com/)).toBeVisible();
  },
};

export const LoopNotOnThisIld: Story = {
  args: {
    workItem: {
      ...workItem,
      status: WorkItemStatus.Ready,
      tags: ["Fast"],
      loopName: "Fast",
      startBlock: { kind: "missingLoop", name: "Fast", reason: "No such loop." },
    },
  },
  play: async ({ canvasElement }) => {
    const row = within(canvasElement).getByText("Loop").parentElement;
    await expect(row).toHaveTextContent("Fast · not on this ILD");
  },
};

export const FormOpen: Story = {
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await userEvent.click(canvas.getByRole("button", { name: /Link issue/ }));
    await expect(canvas.getByLabelText("Issue URL")).toBeVisible();
    await expect(canvas.getByRole("button", { name: "Link" })).toBeVisible();
    await expect(canvas.getByRole("button", { name: "Cancel" })).toBeVisible();
  },
};

export const RefusalShown: Story = {
  args: {
    detail: detailOf(() => Promise.reject({ message: "This issue is not on GitHub." })),
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await userEvent.click(canvas.getByRole("button", { name: /Link issue/ }));
    await userEvent.type(canvas.getByLabelText("Issue URL"), "https://elsewhere.test/i/1");
    await userEvent.click(canvas.getByRole("button", { name: "Link" }));
    await expect(await canvas.findByRole("alert")).toHaveTextContent(
      "This issue is not on GitHub.",
    );
    await expect(canvas.getByLabelText("Issue URL")).toBeVisible();
  },
};
