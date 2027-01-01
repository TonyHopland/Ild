import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, spyOn, userEvent, waitFor, within } from "storybook/test";
import ExternalAccessSettings from "./ExternalAccessSettings";
import "../Settings.css";
import { externalGrantService } from "../../../services/externalGrants";
import { GRANT_PRESETS } from "../../../utils/actorPermissions";
import type { ExternalAgentGrant, ExternalGrantRequest } from "../../../types";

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
  kind: ExternalGrantRequest["kind"],
  id: string,
  target: string | null,
  summary: string,
): ExternalGrantRequest => ({ kind, id, target, summary, rationale: null, createdAt: now });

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
export const PendingRequests: Story = {
  beforeEach: () => {
    spyOn(externalGrantService, "get").mockResolvedValue({
      grant,
      pendingRequests: [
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

/** On a phone (390 px) the grant's texts take the full width and the buttons go below them. */
export const OnAPhone: Story = {
  globals: { viewport: { value: "phone", isRotated: false } },
  parameters: {
    viewport: {
      options: { phone: { name: "Phone", styles: { width: "390px", height: "844px" } } },
    },
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const details = await canvas.findByRole("button", { name: "Details" });
    const badge = canvas.getByTitle(/Manage runs: Allow/);
    await expect(details.getBoundingClientRect().top).toBeGreaterThanOrEqual(
      badge.getBoundingClientRect().bottom,
    );
    await expect(document.documentElement.scrollWidth).toBeLessThanOrEqual(window.innerWidth);
  },
};

/** Why an action failed stays above the page until dismissed. */
export const ActionFailed: Story = {
  beforeEach: () => {
    spyOn(externalGrantService, "revokeAll").mockRejectedValue(new Error("The server said no."));
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const revokeAll = await canvas.findByRole("button", { name: "Revoke all" });
    await waitFor(() => expect(revokeAll).toBeEnabled());
    await userEvent.click(revokeAll);
    await expect(await canvas.findByRole("alert")).toHaveTextContent("The server said no.");
    await expect(canvas.getByRole("button", { name: "Dismiss" })).toBeVisible();
  },
};
