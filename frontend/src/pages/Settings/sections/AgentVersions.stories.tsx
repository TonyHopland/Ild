import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, spyOn, within } from "storybook/test";
import AgentVersions from "./AgentVersions";
import "../Settings.css";
import { managedAgentService } from "../../../services/auth";
import type { ManagedAgentStatus, StoreInventoryItem } from "../../../types";

const agent = (over: Partial<ManagedAgentStatus>): ManagedAgentStatus => ({
  key: "claude-code",
  displayName: "Claude Code",
  npmPackage: "@anthropic-ai/claude-code",
  installedVersion: "2.1.0",
  latestVersion: "2.1.0",
  updateAvailable: false,
  error: null,
  previousVersion: null,
  heldVersion: null,
  autoInstallVersion: null,
  autoInstallAfter: null,
  installing: false,
  installError: null,
  ...over,
});

const item = (over: Partial<StoreInventoryItem>): StoreInventoryItem => ({
  name: "Claude Code",
  version: "2.1.0",
  repository: null,
  bytes: 240_000_000,
  askedAt: new Date(Date.now() - 3_600_000).toISOString(),
  replaced: false,
  removedAt: null,
  cleanUpFrom: null,
  ...over,
});

const listed = (agents: ManagedAgentStatus[]) => () => {
  spyOn(managedAgentService, "getAll").mockResolvedValue(agents);
};

const meta = {
  title: "Settings/AgentVersions",
  component: AgentVersions,
  args: { stored: [], settled: true },
} satisfies Meta<typeof AgentVersions>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Statuses: Story = {
  args: {
    stored: [
      item({}),
      item({
        version: "2.0.9",
        replaced: true,
        removedAt: new Date(Date.now() + 24 * 3600 * 1000).toISOString(),
        cleanUpFrom: new Date(Date.now() + 24 * 3600 * 1000).toISOString(),
      }),
      item({ name: "Node (runs the agents)", version: "24.11.0" }),
    ],
  },
  beforeEach: listed([
    agent({ previousVersion: "2.0.9" }),
    agent({
      key: "opencode",
      displayName: "OpenCode",
      installedVersion: "2.5.1",
      latestVersion: "2.6.0",
      updateAvailable: true,
      autoInstallVersion: "2.6.0",
      autoInstallAfter: new Date(Date.now() + 3 * 24 * 3600 * 1000).toISOString(),
    }),
    agent({
      key: "copilot",
      displayName: "GitHub Copilot",
      installedVersion: "1.0.11",
      latestVersion: "1.0.12",
      updateAvailable: true,
      previousVersion: "1.0.10",
      heldVersion: "1.0.12",
    }),
    agent({ key: "codex", displayName: "Codex", installedVersion: null, updateAvailable: true }),
  ]),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByText("Not installed")).toBeVisible();
    await expect(
      within(canvas.getByRole("list", { name: "Claude Code in the toolchain store" })).getByText(
        /Removed by itself about .*\./,
      ),
    ).toBeVisible();
    await expect(canvas.getByText("Node (runs the agents)")).toBeVisible();
  },
};

export const Installing: Story = {
  beforeEach: listed([
    agent({ installedVersion: null, latestVersion: null, installing: true }),
    agent({ key: "pi", displayName: "Pi", previousVersion: "2.0.9", installing: true }),
  ]),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByRole("button", { name: "Installing…" })).toBeDisabled();
    await expect(canvas.getByRole("button", { name: "Updating…" })).toBeDisabled();
    await expect(canvas.getByRole("button", { name: "Roll back to 2.0.9" })).toBeDisabled();
  },
};

const failed = agent({
  installedVersion: null,
  updateAvailable: true,
  installError:
    "npm install of @anthropic-ai/claude-code@latest failed (exit 1): npm error request to https://registry.example.com/@anthropic-ai%2fclaude-code failed, reason: connect ECONNREFUSED",
});

export const Failed: Story = {
  beforeEach: listed([failed]),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByRole("button", { name: "Install 2.1.0" })).toBeEnabled();
    await expect(canvas.getByText(/ECONNREFUSED/)).toBeVisible();
  },
};

export const UpdateFailed: Story = {
  beforeEach: listed([
    agent({
      latestVersion: "2.2.0",
      updateAvailable: true,
      installError: "'claude --version' does not start (exit 1): Illegal instruction",
    }),
  ]),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByText("v2.1.0")).toBeVisible();
    await expect(canvas.getByText(/does not start/)).toBeVisible();
    await expect(canvas.getByRole("button", { name: "Update to 2.2.0" })).toBeEnabled();
  },
};

export const FromRunnerImage: Story = {
  beforeEach: listed([
    agent({ installedVersion: null, latestVersion: null, fromRunnerImage: true }),
  ]),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByText("From the runner image")).toBeVisible();
    await expect(canvas.queryByRole("button")).toBeNull();
  },
};

export const Phone: Story = {
  args: Statuses.args,
  beforeEach: listed([
    failed,
    agent({
      key: "copilot",
      displayName: "GitHub Copilot",
      installedVersion: "1.0.11-preview.20261228",
      latestVersion: "1.0.12-preview.20261229",
      updateAvailable: true,
      previousVersion: "1.0.10-preview.20261227",
    }),
  ]),
  globals: { viewport: { value: "phone", isRotated: false } },
  parameters: {
    viewport: {
      options: { phone: { name: "Phone", styles: { width: "390px", height: "844px" } } },
    },
  },
  play: async ({ canvasElement }) => {
    const section = await within(canvasElement).findByRole("region", { name: "Agents" });
    await within(section).findByRole("button", { name: "Install 2.1.0" });
    await expect(document.documentElement.scrollWidth).toBeLessThanOrEqual(window.innerWidth);
    // Nothing is cut, and nothing scrolls on its own inside the page.
    for (const element of section.querySelectorAll<HTMLElement>("*:not(button)")) {
      await expect(getComputedStyle(element).overflow).toBe("visible");
      await expect(element.getBoundingClientRect().right).toBeLessThanOrEqual(window.innerWidth);
    }
    for (const button of section.querySelectorAll("button")) {
      await expect(button.scrollWidth).toBeLessThanOrEqual(button.clientWidth);
    }
  },
};
