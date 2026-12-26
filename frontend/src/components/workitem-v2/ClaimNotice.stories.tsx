import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect } from "storybook/test";
import { heldBy, lapsedFrom } from "../../test-fixtures/claims";
import { workItem } from "../../test-fixtures/runs";
import { WorkItemStatus, type WorkItem } from "../../types";
import { HeldNotice, LapseNotice } from "./ClaimNotice";

const LONG_NAME = "the-machine-under-the-desk-in-the-attic-room-of-somebody";

const lapsed = (more: Partial<WorkItem>) => {
  const item = workItem({
    status: WorkItemStatus.HumanFeedback,
    currentLoopRunId: null,
    claim: lapsedFrom("Gaming PC"),
    ...more,
  });
  return <LapseNotice item={item} lapse={item.claim!.lapsed!} onMove={async () => {}} />;
};

const meta = {
  title: "WorkItem/ClaimNotice",
  decorators: [
    (Story) => (
      <div style={{ width: 340 }}>
        <Story />
      </div>
    ),
  ],
  play: async ({ canvasElement }) => {
    const notice = canvasElement.querySelector(".claim-notice")!;
    await expect(notice.scrollWidth).toBeLessThanOrEqual(notice.clientWidth);
  },
} satisfies Meta;

export default meta;
type Story = StoryObj<typeof meta>;

export const Held: Story = {
  render: () => (
    <HeldNotice
      holder={heldBy("Gaming PC", { url: "https://gaming.example" }).holder!}
      itemId="12"
    />
  ),
};

export const HeldByALongNameWithoutAddress: Story = {
  render: () => <HeldNotice holder={heldBy(LONG_NAME).holder!} itemId="12" />,
};

export const HeldSinceAnUnknownTime: Story = {
  render: () => (
    <HeldNotice
      holder={heldBy("Gaming PC", { lastSeenAt: null, expiresAt: null }).holder!}
      itemId="12"
    />
  ),
};

export const LapsedWithPullRequest: Story = {
  render: () =>
    lapsed({
      statusReason:
        "Gaming PC stopped answering. This item has a pull request: https://git.example.com/example/a-repository-with-a-long-name/pulls/1234",
    }),
};

export const LapsedWhileItWaited: Story = {
  render: () => lapsed({ statusReason: "Human Input Needed" }),
};

export const LapsedBackInTheQueue: Story = {
  render: () => lapsed({ status: WorkItemStatus.Ready }),
};
