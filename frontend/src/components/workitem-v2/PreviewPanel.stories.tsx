import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, within } from "storybook/test";
import { workItem } from "../../test-fixtures/runs";
import type { WorktreePreviewService } from "../../types";
import { PreviewPanel } from "./panels";
import type { WorkItemDetail } from "./useWorkItemDetail";
import "./workitem-v2.css";

const service: WorktreePreviewService = {
  name: "api",
  portAlias: "backend",
  status: "running",
  port: 5100,
  suggestedPort: 5100,
  healthUrl: "http://127.0.0.1:5100/health",
  publicUrl: "http://wi-14.ild.example.test",
  localUrl: "http://127.0.0.1:5100",
  agentUrl: null,
  logFilePath: null,
  processId: 42,
  exitCode: null,
};

const detail = (...services: WorktreePreviewService[]) =>
  ({
    preview: { configured: true, state: "running", profileName: "app", services },
    previewLoading: false,
    previewStarting: false,
    previewError: null,
    previewPodLost: false,
    previewRestore: { note: null },
    repositories: [],
  }) as unknown as WorkItemDetail;

const meta = {
  title: "WorkItem/PreviewPanel",
  component: PreviewPanel,
  decorators: [
    (Story) => (
      <div style={{ maxWidth: 640 }}>
        <Story />
      </div>
    ),
  ],
  args: { workItem: workItem({ id: "14", worktreePath: "/runs/wt" }) },
} satisfies Meta<typeof PreviewPanel>;

export default meta;
type Story = StoryObj<typeof meta>;

export const HostnameTaken: Story = {
  args: { detail: detail({ ...service, hostname: "backend", hostnameTakenBy: "12" }) },
  play: async ({ canvasElement }) => {
    await expect(
      within(canvasElement).getByText(
        "The name backend was taken by work item 12 when this service started.",
        { exact: false },
      ),
    ).toBeVisible();
    const table = canvasElement.querySelector("table")!;
    await expect(table.scrollWidth).toBeLessThanOrEqual(table.parentElement!.clientWidth);
    const link = canvasElement.querySelector(".preview-url")!.getBoundingClientRect();
    const note = canvasElement.querySelector(".preview-message")!.getBoundingClientRect();
    await expect(note.top).toBeGreaterThanOrEqual(link.bottom);
  },
};

export const SelfContainedProfile: Story = {
  args: {
    detail: {
      ...detail(),
      preview: {
        configured: true,
        state: "stopped",
        profileName: "seeded",
        profiles: [{ name: "seeded", selfContained: true, services: [] }],
        services: [{ ...service, status: "stopped" }],
      },
    } as unknown as WorkItemDetail,
  },
  play: async ({ canvasElement }) => {
    await expect(
      within(canvasElement).getByText("This profile is self-contained", { exact: false }),
    ).toBeVisible();
  },
};
