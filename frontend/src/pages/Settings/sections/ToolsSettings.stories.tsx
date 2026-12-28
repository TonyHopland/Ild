import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, spyOn, userEvent, within } from "storybook/test";
import ToolsSettings from "./ToolsSettings";
import "../Settings.css";
import { storeToolService } from "../../../services/auth";
import type { StoreTool } from "../../../types";

const tool = (over: Partial<StoreTool>): StoreTool => ({
  id: "t1",
  name: "terraform",
  kind: "ByName",
  spec: "terraform",
  script: null,
  binFolder: "",
  state: "Installed",
  installed: true,
  version: "1.14.2",
  error: null,
  log: null,
  path: "/opt/ild-user-tools/terraform/current",
  ...over,
});

const listed = (tools: StoreTool[]) => () => {
  spyOn(storeToolService, "list").mockResolvedValue({ enabled: true, tools });
};

const meta = {
  title: "Settings/ToolsSettings",
  component: ToolsSettings,
} satisfies Meta<typeof ToolsSettings>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Empty: Story = {
  beforeEach: listed([]),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByText("No tools yet.")).toBeVisible();
    await userEvent.click(canvas.getByRole("button", { name: "Add tool" }));
    await expect(canvas.getByLabelText("Tool")).toHaveFocus();
    await expect(canvas.getByRole("button", { name: "Add tool" })).toBeDisabled();
    await userEvent.click(canvas.getByRole("button", { name: "By script" }));
    await expect(canvas.getByLabelText("Install script")).toBeVisible();
  },
};

export const Installing: Story = {
  beforeEach: listed([tool({ state: "Installing", installed: false, version: null })]),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByText("Installing")).toBeVisible();
    await expect(canvas.getByRole("button", { name: "Update now" })).toBeDisabled();
  },
};

export const Installed: Story = { beforeEach: listed([tool({})]) };

const failed = tool({
  name: "chrome",
  kind: "ByScript",
  spec: null,
  script: "curl -fsSL https://downloads.example.com/chrome.deb -o chrome.deb",
  binFolder: "bin",
  state: "Failed",
  version: "141.0.7390.54",
  path: "/opt/ild-user-tools/chrome/current",
  error:
    "the install script failed with exit code 22\nThe egress proxy refused downloads.example.com:443; allow these hosts in the Installers scope of Settings → Network.",
  log: "curl: (22) The requested URL returned error: 403\nhttps://downloads.example.com/linux/chrome-stable/deb/pool/main/g/google-chrome-stable/google-chrome-stable_141.0.7390.54-1_amd64.deb",
});

export const Failed: Story = {
  beforeEach: listed([failed]),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByRole("button", { name: "Retry" })).toBeEnabled();
    await expect(canvas.getByText("Version 141.0.7390.54 stays in use.")).toBeVisible();
    await expect(canvas.getByText(/returned error: 403/)).not.toBeVisible();
  },
};

export const StoreOff: Story = {
  beforeEach: () => {
    spyOn(storeToolService, "list").mockResolvedValue({
      enabled: false,
      tools: [tool({ state: "Queued", installed: false, version: null })],
    });
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByText("Not installed")).toBeVisible();
    await expect(canvas.queryByText("Installing")).not.toBeInTheDocument();
  },
};

export const Phone: Story = {
  beforeEach: listed([tool({}), { ...failed, id: "t2" }]),
  globals: { viewport: { value: "phone", isRotated: false } },
  parameters: {
    viewport: {
      options: { phone: { name: "Phone", styles: { width: "390px", height: "844px" } } },
    },
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await userEvent.click(await canvas.findByText("End of the install log"));
    // The log takes its full height: no scroll area inside the page.
    const log = canvas.getByText(/returned error: 403/);
    await expect(log.scrollHeight).toBeLessThanOrEqual(log.clientHeight);
    await expect(getComputedStyle(log).maxHeight).toBe("none");

    const [first] = canvas.getAllByRole("button", { name: "Edit" });
    await userEvent.click(first);
    // The form stands where the entry was, above the entry after it.
    const items = within(canvas.getByRole("list", { name: "Tools" })).getAllByRole("listitem");
    await expect(within(items[0]).getByLabelText("Tool")).toHaveFocus();
    // Long paths and log lines wrap or scroll in their own box, never the page.
    await expect(document.documentElement.scrollWidth).toBeLessThanOrEqual(window.innerWidth);
  },
};
