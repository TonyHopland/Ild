import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, spyOn, within } from "storybook/test";
import "../Settings.css";
import WorkItemServerSettings from "./WorkItemServerSettings";
import { WorkItemHubProvider } from "../../../hooks/useWorkItemHub";
import { workItemServerService } from "../../../services/auth";

const meta = {
  title: "Settings/WorkItemServerSettings",
  component: WorkItemServerSettings,
  decorators: [(Story) => <WorkItemHubProvider>{Story()}</WorkItemHubProvider>],
} satisfies Meta<typeof WorkItemServerSettings>;

export default meta;
type Story = StoryObj<typeof meta>;

export const LongAddress: Story = {
  beforeEach: () => {
    spyOn(workItemServerService, "get").mockResolvedValue({
      url: "https://workitems.internal.engineering.example.com/servers/shared-by-every-team",
      hasApiKey: true,
      pollIntervalSeconds: 60,
      graceIntervalSeconds: 5,
    });
  },
};

export const CouldNotLoad: Story = {
  beforeEach: () => {
    spyOn(workItemServerService, "get").mockRejectedValue(new Error("The server did not answer."));
  },
  play: async ({ canvasElement }) => {
    await expect((await within(canvasElement).findByRole("alert")).textContent).toBe(
      "The server did not answer.Reload the page before these settings can be saved.",
    );
  },
};
