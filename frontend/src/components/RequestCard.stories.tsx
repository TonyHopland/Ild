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

/** As on the Needs you page: the answers carry the number of their key. */
export const Numbered: Story = { args: { shortcuts: true } };

/** The number key of Approve on a merge request asks first. */
export const ConfirmingAMergeByKey: Story = {
  args: {
    shortcuts: true,
    request: makeRequest({
      kind: "merge",
      payload: { prUrl: "https://forge.test/o/r/pull/3", headSha: "abcdef0123456789" },
    }),
  },
  play: async ({ canvasElement }) => {
    // The card may not listen yet when the story starts to play; a further press changes nothing.
    const dialog = await waitFor(async () => {
      await userEvent.keyboard("1");
      return within(canvasElement).getByRole("dialog", { name: "Confirm Approve" });
    });
    await expect(within(dialog).getByRole("button", { name: "Approve" })).toHaveFocus();
    await expect(requestService.approve).not.toHaveBeenCalled();
  },
};

/** Approving deletes, so a click asks first too. */
export const ConfirmingADeletion: Story = {
  args: {
    request: makeRequest({
      kind: "workItemDelete",
      payload: { rationale: "A duplicate of #12." },
      snapshot: { title: "Old title", status: "Backlog" },
      workItemTitle: "Old title",
    }),
  },
  play: async ({ canvasElement }) => {
    const card = within(canvasElement);
    await userEvent.click(card.getByRole("button", { name: "Delete work item" }));
    const dialog = card.getByRole("dialog", { name: "Confirm Delete work item" });
    await expect(within(dialog).getByRole("button", { name: "Delete work item" })).toHaveFocus();
    await expect(requestService.approve).not.toHaveBeenCalled();
  },
};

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

export const RejectedByChat: Story = {
  args: {
    request: {
      ...makeRequest({
        kind: "openPr",
        payload: { branch: "feature/x", target: "main", title: "Add x", body: "Adds x." },
      }),
      state: "rejected",
      decidedBy: { kind: "chat", name: "Follow 806 (chat)" },
      reason: "The failing test needs a fix",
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
        baseBranchOverride: "next",
        rationale: "The team asked for it.",
      },
    }),
    repositories: {
      repositories: [{ id: "repo-1", name: "ild-core", defaultBranch: "main" } as Repository],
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

export const CreateWorkItemWithOnlyABaseBranch: Story = {
  args: {
    ...CreateWorkItem.args,
    request: makeRequest({
      kind: "createWorkItem",
      payload: {
        title: "Add a report",
        description: "Weekly numbers for the team.",
        repositoryId: "repo-1",
        baseBranchOverride:
          "release/2026-12-weekly-reporting-for-the-whole-team-and-its-neighbours",
      },
    }),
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

export const FromARunOnAnotherServer: Story = {
  args: {
    request: makeRequest({
      kind: "globalVariable",
      workItemId: null,
      requester: { ...edit.requester, kind: "run", workItemId: null, onAnotherServer: true },
      payload: { name: "DeployTarget", value: "staging.example.com", rationale: "It moved." },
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

/** A paste over the limit of the reason stays whole and cannot be sent until it is shortened. */
export const ReasonOverTheLimit: Story = {
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await userEvent.click(canvas.getByRole("button", { name: "Reject" }));
    const reason = canvas.getByLabelText("Rejection reason (optional)");
    await userEvent.click(reason);
    await userEvent.paste("x".repeat(2100));
    await expect(reason).toHaveValue("x".repeat(2100));
    await expect(canvas.getByRole("alert")).toHaveTextContent("at most 2,000 are allowed");
    await expect(
      within(canvas.getByRole("dialog")).getByRole("button", { name: "Reject" }),
    ).toBeDisabled();
  },
};

const onItem = (fields: Partial<AiRequest>) =>
  makeRequest({
    kind: "merge",
    workItemId: "WI-39",
    payload: { headSha: "abcdef0123456789" },
    ...fields,
  });

/** The work item leads: its number and title as a link, the type as a smaller label. */
export const LeadsWithTheWorkItem: Story = {
  args: { request: onItem({ workItemTitle: "Polish the request cards" }) },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(
      canvas.getByRole("link", { name: "#WI-39 Polish the request cards" }),
    ).toHaveAttribute("href", "/taskboard/WI-39");
  },
};

/** An item that could not be read has no title: the card shows its number. */
export const WithoutATitle: Story = {
  args: { request: onItem({ workItemTitle: null }) },
  play: async ({ canvasElement }) => {
    await expect(within(canvasElement).getByRole("link", { name: "#WI-39" })).toBeVisible();
  },
};

/** A long title wraps inside the card and leaves the status where it is. */
export const LongTitle: Story = {
  args: {
    request: onItem({
      workItemTitle:
        "Polish the permission and request screens after the design review of the running app, including a title that never ends and a_word_without_any_break_points_at_all_that_could_push_things_out",
    }),
  },
  decorators: [(Story) => <div style={{ maxWidth: 360 }}>{Story()}</div>],
  play: async ({ canvasElement }) => {
    const card = within(canvasElement).getByTestId("request-card");
    await expect(card.scrollWidth).toBeLessThanOrEqual(card.clientWidth);
    const status = within(card).getByText("Pending");
    await expect(status.getBoundingClientRect().right).toBeLessThanOrEqual(
      card.getBoundingClientRect().right,
    );
  },
};

/** On the work item's own Action tab the item is known, so the type leads. */
export const OnTheItemsOwnActionTab: Story = {
  args: { request: onItem({ workItemTitle: "Polish the request cards" }), itemKnown: true },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByText("Merge the pull request")).toBeVisible();
    await expect(canvas.queryByText(/Polish the request cards/)).toBeNull();
  },
};

/** A phone (390 px): Approve and Reject are at least 44 px high, with room between them. */
export const OnAPhone: Story = {
  args: { request: onItem({ workItemTitle: "Polish the request cards" }) },
  globals: { viewport: { value: "phone", isRotated: false } },
  parameters: {
    viewport: {
      options: { phone: { name: "Phone", styles: { width: "390px", height: "844px" } } },
    },
  },
  decorators: [(Story) => <div style={{ maxWidth: "none" }}>{Story()}</div>],
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(document.documentElement.scrollWidth).toBeLessThanOrEqual(window.innerWidth);
    // The test browser has a mouse, so the touch rule cannot apply: read the rule itself.
    const rules = [...document.styleSheets].flatMap((sheet) => [...sheet.cssRules]);
    const coarse = rules.filter(
      (r): r is CSSMediaRule =>
        r instanceof CSSMediaRule && r.conditionText.includes("pointer: coarse"),
    );
    const text = coarse.flatMap((m) => [...m.cssRules]).map((r) => r.cssText);
    await expect(
      text.some((t) => t.includes(".proposal-card button") && t.includes("min-height: 44px")),
    ).toBe(true);
    await expect(
      text.some((t) => t.includes(".proposal-card .btn") && t.includes("min-height: 44px")),
    ).toBe(true);
    await expect(canvas.getByRole("button", { name: "Approve" })).toBeTruthy();
  },
};
