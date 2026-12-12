import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, fn, spyOn, userEvent, waitFor, within } from "storybook/test";
import EditProposalCard from "./EditProposalCard";
import { workItemService } from "../services/auth";
import type { WorkItem, WorkItemEditProposal } from "../types";

const proposal: WorkItemEditProposal = {
  id: "p-1",
  workItemId: "wi-12",
  status: "Pending",
  proposed: { title: "Sharper title", tags: ["kept-tag", "added-tag"] },
  snapshot: {
    title: "Old title",
    description: "An untouched description.",
    tags: ["kept-tag", "dropped-tag"],
    branchNameOverride: null,
    baseBranchOverride: null,
  },
  rationale: "The old title no longer says what the item is about.",
  rejectionReason: null,
  createdByLoopRunId: null,
  createdByChatSessionId: "chat-1",
  createdAt: "2026-09-26T10:00:00Z",
  decidedAt: null,
};

const meta = {
  title: "Components/EditProposalCard",
  component: EditProposalCard,
  args: { proposal, onSettled: fn() },
  // The card approves and rejects through the work-item service; the spies stand in for the server.
  beforeEach: () => {
    spyOn(workItemService, "approveEditProposal").mockResolvedValue({
      proposal,
      workItem: {} as WorkItem,
    });
    spyOn(workItemService, "rejectEditProposal").mockResolvedValue(proposal);
  },
  decorators: [(Story) => <div style={{ maxWidth: 560 }}>{Story()}</div>],
} satisfies Meta<typeof EditProposalCard>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Pending: Story = {};

export const FromLoopRun: Story = {
  args: { proposal: { ...proposal, createdByChatSessionId: null, requestedByWorkItemId: "wi-3" } },
};

export const Approved: Story = {
  args: { proposal: { ...proposal, status: "Approved", decidedAt: "2026-09-26T10:05:00Z" } },
};

export const Approve: Story = {
  play: async ({ canvasElement, args }) => {
    await userEvent.click(within(canvasElement).getByRole("button", { name: "Approve" }));
    await waitFor(() => expect(args.onSettled).toHaveBeenCalledOnce());
    await expect(workItemService.approveEditProposal).toHaveBeenCalledWith("wi-12", "p-1");
  },
};
