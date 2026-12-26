import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, spyOn, within } from "storybook/test";
import "../Settings.css";
import InstanceSettings from "./InstanceSettings";
import { instanceService } from "../../../services/instance";
import type { InstanceInfo } from "../../../types";

const reads = (read: Partial<InstanceInfo>) => () => {
  spyOn(instanceService, "get").mockResolvedValue({
    name: "Gaming PC",
    nameFromEnvironment: false,
    url: null,
    sameName: [],
    hasOthers: false,
    ...read,
  });
};

const meta = {
  title: "Settings/InstanceSettings",
  component: InstanceSettings,
} satisfies Meta<typeof InstanceSettings>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Editable: Story = { beforeEach: reads({}) };

export const FromTheEnvironment: Story = { beforeEach: reads({ nameFromEnvironment: true }) };

export const AnotherIldHasTheSameName: Story = {
  beforeEach: reads({
    hasOthers: true,
    sameName: [{ name: "Gaming PC", lastSeenAt: new Date(Date.now() - 4 * 60_000).toISOString() }],
  }),
  play: async ({ canvasElement }) => {
    await expect((await within(canvasElement).findByRole("alert")).textContent).toContain(
      "Another ILD is also called Gaming PC, last seen 4 min ago",
    );
  },
};
