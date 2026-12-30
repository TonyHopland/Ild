import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, spyOn, userEvent, within } from "storybook/test";
import ToolsSettings from "./ToolsSettings";
import "../Settings.css";
import { managedAgentService, storeToolService } from "../../../services/auth";
import type { StoreInventoryItem, StoreTool, StoreToolList } from "../../../types";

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
  bytes: 92_000_000,
  older: null,
  ...over,
});

const answer = (over: Partial<StoreToolList>): StoreToolList => ({
  enabled: true,
  tools: [],
  languages: [],
  repositoryTools: [],
  agents: [],
  readAt: null,
  totalBytes: 0,
  totalIncomplete: false,
  cleanUp: null,
  ...over,
});

const item = (over: Partial<StoreInventoryItem>): StoreInventoryItem => ({
  name: "node",
  version: "24.11.0",
  repository: null,
  bytes: 190_000_000,
  askedAt: new Date(Date.now() - 3_600_000).toISOString(),
  kept: false,
  ...over,
});

const held: Partial<StoreToolList> = {
  languages: [
    item({}),
    item({ version: "24.1.0", kept: true }),
    item({ name: "dotnet", version: "10.0.100", bytes: null }),
  ],
  repositoryTools: [
    item({ name: "npm:prettier", version: "3.6.0", repository: "widgets", bytes: 8_000_000 }),
    item({
      name: "cargo:cargo-nextest-with-a-very-long-name-that-has-to-wrap",
      version: "0.9.100-beta.1+build.20261228",
    }),
  ],
  agents: [
    item({ name: "Claude Code", version: "2.1.0" }),
    item({ name: "Node (runs the agents)" }),
  ],
  readAt: new Date(Date.now() - 7_200_000).toISOString(),
  totalBytes: 2_400_000_000,
  totalIncomplete: true,
};

const listed = (tools: StoreTool[]) => () => {
  spyOn(storeToolService, "list").mockResolvedValue(answer({ tools }));
};

const meta = {
  title: "Settings/ToolsSettings",
  component: ToolsSettings,
  beforeEach: () => {
    spyOn(managedAgentService, "getAll").mockResolvedValue([]);
  },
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

export const Installed: Story = {
  beforeEach: listed([tool({ older: { count: 1, bytes: 460_000_000 } })]),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(
      await canvas.findByText(/An older version is still in the store \(438\.7 MB\)/),
    ).toBeVisible();
    await userEvent.click(canvas.getByRole("button", { name: "Remove" }));
    const dialog = within(within(document.body).getByRole("dialog"));
    await expect(
      dialog.getByText(/removed within about two hours, once no run or chat uses them/),
    ).toBeVisible();
    await userEvent.click(dialog.getByRole("button", { name: "Cancel" }));
  },
};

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
    spyOn(storeToolService, "list").mockResolvedValue(
      answer({
        enabled: false,
        tools: [tool({ state: "Queued", installed: false, version: null })],
      }),
    );
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByText("Not installed")).toBeVisible();
    await expect(canvas.queryByRole("button", { name: "Clean up now" })).not.toBeInTheDocument();
    await expect(canvas.queryByText("Installing")).not.toBeInTheDocument();
    await expect(canvas.getByRole("region", { name: "Agents" })).toBeVisible();
  },
};

export const InstalledByIld: Story = {
  beforeEach: () => {
    spyOn(storeToolService, "list").mockResolvedValue(answer({ ...held, tools: [tool({})] }));
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const section = within(await canvas.findByRole("region", { name: "Installed by ILD" }));
    await expect(section.getByText(/The store takes 2.2 GB, not counting/)).toBeVisible();
    await expect(section.getByText("Another ILD's repository, or one removed here")).toBeVisible();
    await expect(section.getByText("Until clean-up")).toBeVisible();
    const agents = within(canvas.getByRole("region", { name: "Agents" }));
    await expect(agents.getByText("Node (runs the agents)")).toBeVisible();
    // One button for the whole store, and none on the rows.
    await expect(section.getByRole("button")).toHaveAccessibleName("Clean up now");
  },
};

export const NothingReadYet: Story = {
  beforeEach: listed([]),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByText(/Nothing read yet/)).toBeVisible();
    await expect(canvas.getByRole("button", { name: "Clean up now" })).toBeEnabled();
  },
};

export const InstalledByIldPhone: Story = {
  beforeEach: InstalledByIld.beforeEach,
  globals: { viewport: { value: "phone", isRotated: false } },
  parameters: {
    viewport: {
      options: { phone: { name: "Phone", styles: { width: "390px", height: "844px" } } },
    },
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const section = await canvas.findByRole("region", { name: "Installed by ILD" });
    await expect(document.documentElement.scrollWidth).toBeLessThanOrEqual(window.innerWidth);
    // Nothing is cut, and nothing scrolls on its own inside the page.
    for (const element of [section, ...section.querySelectorAll<HTMLElement>("*")]) {
      await expect(getComputedStyle(element).overflow).toBe("visible");
      await expect(element.getBoundingClientRect().right).toBeLessThanOrEqual(window.innerWidth);
    }
  },
};

const cleanedUp = (over: Partial<NonNullable<StoreToolList["cleanUp"]>>) => ({
  running: false,
  finishedAt: new Date().toISOString(),
  removed: 0,
  freedBytes: 0,
  removedNames: [],
  error: null,
  ...over,
});

export const CleanUpRunning: Story = {
  beforeEach: () => {
    spyOn(storeToolService, "list")
      .mockResolvedValueOnce(answer(held))
      .mockResolvedValue(answer({ ...held, cleanUp: cleanedUp({ running: true }) }));
    spyOn(storeToolService, "cleanUp").mockResolvedValue();
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await userEvent.click(await canvas.findByRole("button", { name: "Clean up now" }));
    await expect(await canvas.findByRole("button", { name: "Cleaning up…" })).toBeDisabled();
    await expect(storeToolService.cleanUp).toHaveBeenCalledOnce();
  },
};

export const CleanUpDone: Story = {
  beforeEach: () => {
    spyOn(storeToolService, "list").mockResolvedValue(
      answer({
        ...held,
        cleanUp: cleanedUp({
          removed: 8,
          freedBytes: 460_000_000,
          removedNames: [
            "dotnet 10.0.100",
            "Pi 1.11.0",
            "NuGet credential provider",
            "cargo:cargo-nextest-with-a-very-long-name-that-has-to-wrap 0.9.100",
            "tools of a removed repository",
            "node 24.1.0",
            "download caches",
          ],
        }),
      }),
    );
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByRole("status")).toHaveTextContent(
      "freed 438.7 MB: dotnet 10.0.100, Pi 1.11.0, NuGet credential provider, cargo:cargo-nextest-with-a-very-long-name-that-has-to-wrap 0.9.100, tools of a removed repository, and 2 more.",
    );
    await expect(canvas.getByRole("button", { name: "Clean up now" })).toBeEnabled();
  },
};

export const CleanUpDonePhone: Story = {
  beforeEach: CleanUpDone.beforeEach,
  globals: InstalledByIldPhone.globals,
  parameters: InstalledByIldPhone.parameters,
  play: async ({ canvasElement }) => {
    const status = await within(canvasElement).findByRole("status");
    await expect(status.scrollWidth).toBeLessThanOrEqual(status.clientWidth);
    await expect(status.getBoundingClientRect().right).toBeLessThanOrEqual(window.innerWidth);
  },
};

export const CleanUpFailedPhone: Story = {
  beforeEach: () => {
    spyOn(storeToolService, "list").mockResolvedValue(
      answer({
        ...held,
        cleanUp: cleanedUp({
          error:
            "Could not clean up ild-tools-repo-0f8fad5bd9cb469fa16570867728950e: the prune of the toolchain store failed\nCould not list the repo zones: the engine did not answer",
        }),
      }),
    );
  },
  globals: InstalledByIldPhone.globals,
  parameters: InstalledByIldPhone.parameters,
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByRole("alert")).toHaveTextContent(/Clean-up failed .*the prune/);
    await expect(canvas.queryByText(/there was nothing to remove/)).not.toBeInTheDocument();
    await expect(document.documentElement.scrollWidth).toBeLessThanOrEqual(window.innerWidth);
  },
};

export const Phone: Story = {
  beforeEach: listed([tool({ older: { count: 2, bytes: null } }), { ...failed, id: "t2" }]),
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
    await expect(
      canvas.getByText(
        "2 older versions are still in the store. They go once no run or chat uses them.",
      ),
    ).toBeVisible();
    await expect(document.documentElement.scrollWidth).toBeLessThanOrEqual(window.innerWidth);

    const [first] = canvas.getAllByRole("button", { name: "Edit" });
    await userEvent.click(first);
    // An open form is not discarded by opening another.
    await expect(canvas.getByRole("button", { name: "Edit" })).toBeDisabled();
    // The form stands where the entry was, above the entry after it.
    const items = within(canvas.getByRole("list", { name: "Tools" })).getAllByRole("listitem");
    await expect(within(items[0]).getByLabelText("Tool")).toHaveFocus();
    // Long paths and log lines wrap or scroll in their own box, never the page.
    await expect(document.documentElement.scrollWidth).toBeLessThanOrEqual(window.innerWidth);
  },
};
