import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, fn, spyOn, userEvent, waitFor, within } from "storybook/test";
import RequestCard from "./RequestCard";
import { requestService } from "../services/requests";
import { makeRequest } from "../test-support.requests";
import type { AiRequest, Repository } from "../types";

const edit = makeRequest({
  payload: {
    title: "Sharper title",
    tags: ["kept-tag", "added-tag"],
    rationale: "The old title is vague.",
  },
  snapshot: { title: "Old title", description: "", tags: ["kept-tag", "dropped-tag"] },
});

const meta = {
  title: "Components/RequestCard",
  component: RequestCard,
  args: { request: edit, onSettled: fn() },
  // The card decides through the requests API; the spies stand in for the server.
  beforeEach: () => {
    spyOn(requestService, "approve").mockResolvedValue({} as AiRequest);
    spyOn(requestService, "reject").mockResolvedValue({} as AiRequest);
  },
  decorators: [(Story) => <div style={{ maxWidth: 560 }}>{Story()}</div>],
} satisfies Meta<typeof RequestCard>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Pending: Story = {};

export const Approved: Story = {
  args: {
    request: {
      ...edit,
      state: "approved",
      decidedBy: { kind: "human", name: "ada" },
      decidedAt: "2026-09-26T10:05:00Z",
    },
  },
};

export const Rejected: Story = {
  args: {
    request: {
      ...edit,
      state: "rejected",
      decidedBy: { kind: "human", name: "ada" },
      reason: "Not this sprint",
    },
  },
};

export const Stale: Story = {
  args: {
    request: {
      ...edit,
      state: "stale",
      failureMessage: "The work item changed since it was asked.",
    },
  },
};

export const Withdrawn: Story = { args: { request: { ...edit, state: "withdrawn" } } };

export const Superseded: Story = {
  args: { request: { ...edit, state: "stale", superseded: true } },
};

export const StillPendingAfterAFailedGate: Story = {
  args: {
    request: makeRequest({
      kind: "merge",
      payload: {
        prUrl: "https://forge.test/o/r/pull/3",
        headSha: "abcdef0123456789",
        deleteBranch: true,
      },
    }),
  },
  beforeEach: () => {
    spyOn(requestService, "approve").mockRejectedValue({
      status: 409,
      message: "Not done yet: the checks have not passed.",
    });
  },
  play: async ({ canvasElement }) => {
    await userEvent.click(within(canvasElement).getByRole("button", { name: "Approve" }));
    await expect(await within(canvasElement).findByRole("alert")).toHaveTextContent(
      "checks have not passed",
    );
  },
};

export const OpenPullRequest: Story = {
  args: {
    request: makeRequest({
      kind: "openPr",
      payload: { branch: "feature/x", target: "main", title: "Add x", body: "Adds the **x**." },
    }),
  },
};

/** The title and description being edited before the approve; the fields stay within the card. */
export const OpenPullRequestEditing: Story = {
  args: OpenPullRequest.args,
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await userEvent.click(canvas.getByRole("button", { name: "Edit" }));
    const title = canvas.getByLabelText("Title");
    await userEvent.clear(title);
    await userEvent.type(title, "Add x, with tests");
    await userEvent.click(canvas.getByRole("tab", { name: "Preview" }));
    await expect(canvas.getByText("x").tagName).toBe("STRONG");
    const card = canvas.getByTestId("request-card").getBoundingClientRect();
    for (const field of [title, canvas.getByTestId("open-pr-edit-preview")])
      await expect(field.getBoundingClientRect().right).toBeLessThanOrEqual(card.right);
  },
};

export const OpenPullRequestApprovedWithEdits: Story = {
  args: {
    request: makeRequest({
      kind: "openPr",
      state: "approved",
      decidedBy: { kind: "human", name: "ada" },
      decidedAt: "2026-09-26T11:00:00Z",
      payload: { branch: "feature/x", target: "main", title: "Add x", body: "Adds the **x**." },
      approvedPayload: {
        branch: "feature/x",
        target: "main",
        title: "Add x, with tests",
        body: "Adds the **x** and its tests.",
      },
    }),
  },
};

export const CreateWorkItem: Story = {
  args: {
    request: makeRequest({
      kind: "createWorkItem",
      payload: {
        title: "Add a report",
        description: "Weekly numbers for the team.",
        repositoryId: "repo-1",
        tags: ["Backend"],
        dependencies: ["wi-4"],
        branchNameOverride: "feature/report",
        baseBranchOverride: "main",
        useExistingBranch: false,
        rationale: "The team asked for it.",
      },
    }),
    repositories: {
      repositories: [{ id: "repo-1", name: "ild-core" } as Repository],
      loaded: true,
      failed: false,
    },
  },
};

export const CreateWorkItemWithRepositoriesUnread: Story = {
  args: {
    ...CreateWorkItem.args,
    repositories: { repositories: [], loaded: false, failed: true },
  },
};

export const ControlRun: Story = {
  args: {
    request: makeRequest({
      kind: "controlRun",
      payload: { action: "reorder", belowId: "wi-9", rationale: "This one is urgent." },
    }),
  },
};

export const FromAGrant: Story = {
  args: {
    request: makeRequest({
      kind: "issueComment",
      requester: {
        ...edit.requester,
        kind: "grant",
        id: "g-1",
        grantName: "Codex",
        linkable: false,
      },
      payload: { issueUrl: "https://tracker.test/o/r/issues/7", body: "It works now." },
    }),
  },
};

export const Approve: Story = {
  play: async ({ canvasElement, args }) => {
    await userEvent.click(within(canvasElement).getByRole("button", { name: "Approve" }));
    await waitFor(() => expect(args.onSettled).toHaveBeenCalledOnce());
    await expect(requestService.approve).toHaveBeenCalledWith("r-1");
  },
};

export const RejectWithAReason: Story = {
  play: async ({ canvasElement, args }) => {
    const canvas = within(canvasElement);
    await userEvent.click(canvas.getByRole("button", { name: "Reject" }));
    await userEvent.type(canvas.getByLabelText("Rejection reason (optional)"), "Not now");
    await userEvent.click(
      within(canvas.getByRole("dialog")).getByRole("button", { name: "Reject" }),
    );
    await waitFor(() => expect(args.onSettled).toHaveBeenCalledOnce());
    await expect(requestService.reject).toHaveBeenCalledWith("r-1", "Not now");
  },
};
