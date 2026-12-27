import { useState } from "react";
import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, within } from "storybook/test";
import { BranchRenameOffer, BranchRenameStatus } from "./BranchRename";
import type { RunBranchRenameState } from "../../types";

const eligible: RunBranchRenameState = {
  eligible: true,
  lockedReason: null,
  lockedMessage: null,
  pendingBranchName: null,
  lastRenameNote: null,
  lastRenameDropped: false,
};

function locked(
  lockedReason: RunBranchRenameState["lockedReason"],
  lockedMessage: string,
): RunBranchRenameState {
  return { ...eligible, eligible: false, lockedReason, lockedMessage };
}

function Offer({ state }: { state: RunBranchRenameState }) {
  const [checked, setChecked] = useState(false);
  return (
    <div className="form-group" style={{ maxWidth: 480 }}>
      <BranchRenameOffer state={state} checked={checked} onChange={setChecked} />
    </div>
  );
}

const meta = {
  title: "WorkItem/BranchRename",
  component: Offer,
} satisfies Meta<typeof Offer>;

export default meta;
type Story = StoryObj<typeof meta>;

/** The run is live and its branch is not pushed: the person may rename it too. */
export const Eligible: Story = {
  args: { state: eligible },
  play: async ({ canvasElement }) => {
    await expect(
      within(canvasElement).getByRole("checkbox", { name: /Also rename the current run's branch/ }),
    ).toBeEnabled();
  },
};

export const LockedPushed: Story = {
  args: {
    state: locked("pushed", "The branch is already pushed to origin, so its name is locked."),
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByText(/it has already been pushed/)).toBeVisible();
    await expect(canvas.queryByRole("checkbox")).toBeNull();
  },
};

export const LockedPrOpen: Story = {
  args: {
    state: locked("pr-open", "A pull request is open for the branch, so its name is locked."),
  },
  play: async ({ canvasElement }) => {
    await expect(within(canvasElement).getByText(/it has an open PR/)).toBeVisible();
  },
};

export const ContinuesExistingBranch: Story = {
  args: { state: locked("existing-branch", "The run continues an existing branch.") },
  play: async ({ canvasElement }) => {
    await expect(
      within(canvasElement).getByText(/already on the remote when the run started/),
    ).toBeVisible();
  },
};

export const LockedOriginUnreachable: Story = {
  args: { state: locked("origin-unreachable", "Origin could not be reached.") },
  play: async ({ canvasElement }) => {
    await expect(within(canvasElement).getByText(/the remote could not be reached/)).toBeVisible();
  },
};

/** A run that has ended says nothing: the field is for the next run. */
export const RunEnded: Story = {
  args: { state: locked("ended", "The run has ended.") },
  play: async ({ canvasElement }) => {
    await expect(canvasElement.textContent).toBe("");
  },
};

/** The status line shown on the run until the rename is applied, and after. */
export const Pending: Story = {
  args: { state: eligible },
  render: () => <BranchRenameStatus pendingBranchName="feature/better-name" />,
  play: async ({ canvasElement }) => {
    await expect(within(canvasElement).getByTestId("branch-rename-pending")).toHaveTextContent(
      "feature/better-name",
    );
  },
};

export const Applied: Story = {
  args: { state: eligible },
  render: () => (
    <BranchRenameStatus note="Branch renamed `ild/wi-1-run-ab12` → `feature/better-name`" />
  ),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByTestId("branch-rename-note")).toHaveTextContent("Branch renamed");
    await expect(canvas.queryByRole("alert")).toBeNull();
  },
};

export const Dropped: Story = {
  args: { state: eligible },
  render: () => (
    <BranchRenameStatus
      dropped
      note="Dropped: The branch is already pushed to origin, so its name is locked."
    />
  ),
  play: async ({ canvasElement }) => {
    await expect(within(canvasElement).getByRole("alert")).toHaveTextContent("Dropped:");
  },
};
