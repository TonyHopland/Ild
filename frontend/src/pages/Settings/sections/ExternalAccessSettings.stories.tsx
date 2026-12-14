import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, spyOn, userEvent, within } from "storybook/test";
import ExternalAccessSettings from "./ExternalAccessSettings";
import { externalGrantService } from "../../../services/externalGrants";
import { GRANT_PRESETS } from "../../../utils/actorPermissions";
import type { ExternalAgentGrant, ExternalGrantProposal } from "../../../types";

const now = new Date().toISOString();
const grant: ExternalAgentGrant = {
  id: "g1",
  name: "Claude Code",
  permissions: GRANT_PRESETS[1].permissions,
  createdBy: "admin",
  createdAt: now,
  expiresAt: new Date(Date.now() + 3_600_000).toISOString(),
  status: "active",
};

const proposal = (
  kind: ExternalGrantProposal["kind"],
  id: string,
  target: string | null,
  summary: string,
): ExternalGrantProposal => ({ kind, id, target, summary, rationale: null, createdAt: now });

const meta = {
  title: "Settings/ExternalAccessSettings",
  component: ExternalAccessSettings,
  beforeEach: () => {
    spyOn(externalGrantService, "list").mockResolvedValue([grant]);
    spyOn(externalGrantService, "getPermissions").mockResolvedValue({
      permissions: grant.permissions,
      selectedWorkItemIds: [],
    });
  },
} satisfies Meta<typeof ExternalAccessSettings>;

export default meta;
type Story = StoryObj<typeof meta>;

/** A proposal links to where it is decided; one with no known place, or no target, is plain text. */
export const PendingProposals: Story = {
  beforeEach: () => {
    spyOn(externalGrantService, "get").mockResolvedValue({
      grant,
      pendingProposals: [
        proposal("merge", "a", "WI-1", "Merge WI-1"),
        proposal("loopTemplate", "b", "tpl-9", "Change the review template"),
        proposal("createWorkItem", "c", null, "Create a work item"),
      ],
      activity: [],
    });
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await userEvent.click(await canvas.findByRole("button", { name: "Details" }));
    await expect(await canvas.findByRole("link", { name: "Merge WI-1" })).toHaveAttribute(
      "href",
      "/taskboard/WI-1",
    );
    await expect(canvas.getByRole("link", { name: "Change the review template" })).toHaveAttribute(
      "href",
      "/loop-editor/tpl-9",
    );
    await expect(canvas.getByText("Create a work item")).toBeVisible();
    await expect(canvas.queryByRole("link", { name: "Create a work item" })).toBeNull();
  },
};
