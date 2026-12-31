import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, spyOn, userEvent, within } from "storybook/test";
import ToolsSettings from "./ToolsSettings";
import "../Settings.css";
import {
  managedAgentService,
  settingsService,
  storeToolService,
  ToolSettingKeys,
} from "../../../services/auth";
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

const settings = (over: Partial<StoreToolList["settings"]>): StoreToolList["settings"] => ({
  toolsAutoUpdate: true,
  agentsAutoUpdate: true,
  followsNewVersions: true,
  unusedDays: 14,
  overridden: {},
  ...over,
});

const values: Record<string, string> = {
  [ToolSettingKeys.ToolsAutoUpdate]: "true",
  [ToolSettingKeys.ToolsWaitDays]: "7",
  [ToolSettingKeys.AgentsAutoUpdate]: "true",
  [ToolSettingKeys.AgentsWaitDays]: "1",
  [ToolSettingKeys.LanguagesWaitDays]: "7",
  [ToolSettingKeys.UnusedDays]: "14",
};

const saved = (over: Record<string, string> = {}) => {
  spyOn(settingsService, "get").mockImplementation(async (key) => ({
    key,
    value: { ...values, ...over }[key],
  }));
};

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
  settings: settings({}),
  ...over,
});

const inDays = (days: number) => new Date(Date.now() + days * 24 * 3600 * 1000).toISOString();

const day = (iso: string) => {
  const date = new Date(iso);
  const thisYear = date.getFullYear() === new Date().getFullYear();
  return date.toLocaleDateString(undefined, {
    day: "numeric",
    month: "short",
    year: thisYear ? undefined : "numeric",
  });
};

const item = (over: Partial<StoreInventoryItem>): StoreInventoryItem => ({
  name: "node",
  version: "24.11.0",
  repository: null,
  bytes: 190_000_000,
  askedAt: new Date(Date.now() - 3_600_000).toISOString(),
  replaced: false,
  removedAt: null,
  cleanUpFrom: inDays(2),
  ...over,
});

const held: Partial<StoreToolList> = {
  languages: [
    item({}),
    // Named by nothing any more: it goes two days after it was replaced, and has no last use.
    item({
      version: "24.1.0",
      askedAt: null,
      replaced: true,
      removedAt: inDays(1),
      cleanUpFrom: inDays(1),
    }),
    item({ name: "dotnet", version: "10.0.100", bytes: null }),
  ],
  repositoryTools: [
    item({ name: "npm:prettier", version: "3.6.0", repository: "widgets", bytes: 8_000_000 }),
    // A repository's old set of tools.
    item({
      name: "npm:vite-plus",
      version: "0.1.0",
      repository: "widgets",
      askedAt: inDays(-1),
      replaced: true,
      removedAt: inDays(13),
      cleanUpFrom: inDays(1),
    }),
    item({
      name: "npm:due",
      repository: "widgets",
      askedAt: inDays(-20),
      removedAt: inDays(-1),
      cleanUpFrom: inDays(-18),
    }),
    item({
      name: "npm:far",
      repository: "widgets",
      askedAt: inDays(-3),
      removedAt: inDays(400),
      cleanUpFrom: inDays(-1),
    }),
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
    saved();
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
    await expect(canvas.getByRole("status")).toHaveTextContent(/The toolchain store is off/);
    for (const name of ["Languages", "Repository tools", "Disk space"]) {
      await expect(canvas.queryByRole("region", { name })).not.toBeInTheDocument();
    }
    await expect(canvas.queryByText("Installing")).not.toBeInTheDocument();
    const agents = within(canvas.getByRole("region", { name: "Agents" }));
    await expect(await agents.findByLabelText("Update automatically")).toBeChecked();
    await expect(canvas.getAllByLabelText("Update automatically")).toHaveLength(1);
  },
};

export const Rows: Story = {
  beforeEach: () => {
    spyOn(storeToolService, "list").mockResolvedValue(answer({ ...held, tools: [tool({})] }));
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const languages = within(await canvas.findByRole("region", { name: "Languages" }));
    // Already due, and due more than a year from now.
    await expect(
      canvas.getByText(
        `Last used ${day(inDays(-20))}. Removed by itself at the next daily clean-up, or now with Clean up now.`,
      ),
    ).toBeVisible();
    const farYear = String(new Date(inDays(400)).getFullYear());
    await expect(day(inDays(400))).toContain(farYear);
    await expect(
      canvas.getByText(
        `Last used ${day(inDays(-3))}. Removed by itself about ${day(inDays(400))}, or now with Clean up now.`,
      ),
    ).toBeVisible();
    await expect(
      languages.getByText(`Replaced. Removed by itself about ${day(inDays(1))}.`),
    ).toBeVisible();
    // A row in use says only when it was last used.
    await expect(languages.getAllByText(/last used 1 h ago/)).toHaveLength(2);
    const tools = within(canvas.getByRole("region", { name: "Repository tools" }));
    await expect(
      tools.getByText(
        `Last used ${day(inDays(-1))}. Removed by itself about ${day(inDays(13))}, or with Clean up now from ${day(inDays(1))}.`,
      ),
    ).toBeVisible();
    await expect(tools.getByText("Another ILD's repository, or one removed here")).toBeVisible();
    const disk = within(canvas.getByRole("region", { name: "Disk space" }));
    await expect(disk.getByText(/The store takes 2.2 GB, not counting/)).toBeVisible();
    await expect(disk.getByText(/what was used in the last 14 days/)).toBeVisible();
    const agents = within(canvas.getByRole("region", { name: "Agents" }));
    await expect(agents.getByText("Node (runs the agents)")).toBeVisible();
    // One button for the whole store, and none on the rows.
    await expect(disk.getByRole("button")).toHaveAccessibleName("Clean up now");
  },
};

export const AutomaticCleanUpOff: Story = {
  beforeEach: () => {
    saved({ [ToolSettingKeys.UnusedDays]: "0" });
    spyOn(storeToolService, "list").mockResolvedValue(
      answer({
        ...held,
        settings: settings({ unusedDays: 0 }),
        languages: [item({ askedAt: inDays(-5), cleanUpFrom: inDays(-3) })],
        // With no daily clean-up the server names no time for it on any row.
        repositoryTools: held.repositoryTools?.map((row) => ({ ...row, removedAt: null })),
        agents: held.agents?.map((row) => ({ ...row, removedAt: null })),
      }),
    );
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByText(/Automatic clean-up is off/)).toBeVisible();
    await expect(
      canvas.getByText(`Last used ${day(inDays(-5))}. Removed only with Clean up now.`),
    ).toBeVisible();
    await expect(canvas.queryByText(/Removed by itself (about|at)/)).not.toBeInTheDocument();
  },
};

export const AutomaticUpdatesOff: Story = {
  beforeEach: () => {
    saved({
      [ToolSettingKeys.ToolsAutoUpdate]: "false",
      [ToolSettingKeys.AgentsAutoUpdate]: "false",
    });
    spyOn(storeToolService, "list").mockResolvedValue(
      answer({ settings: settings({ toolsAutoUpdate: false, agentsAutoUpdate: false }) }),
    );
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    for (const name of ["Your tools", "Agents"]) {
      const section = within(await canvas.findByRole("region", { name }));
      await expect(await section.findByText(/gets security fixes until/)).toBeVisible();
      await expect(section.getByLabelText("Update automatically")).not.toBeChecked();
    }
  },
};

export const OverriddenVariable: Story = {
  beforeEach: () => {
    spyOn(storeToolService, "list").mockResolvedValue(
      answer({
        settings: settings({
          overridden: { [ToolSettingKeys.UnusedDays]: "ILD_RUN_TOOLCHAINS_UNUSED_DAYS" },
        }),
      }),
    );
  },
  play: async ({ canvasElement }) => {
    const disk = within(await within(canvasElement).findByRole("region", { name: "Disk space" }));
    await expect(
      disk.getByText(/ILD_RUN_TOOLCHAINS_UNUSED_DAYS is set, but the value here holds/),
    ).toBeVisible();
    await expect(within(canvasElement).getAllByText(/is set, but/)).toHaveLength(1);
  },
};

export const NothingReadYet: Story = {
  beforeEach: listed([]),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByText(/Nothing read yet/)).toBeVisible();
    await expect(canvas.getAllByText(/Nothing read yet/)).toHaveLength(1);
    await expect(canvas.getByRole("button", { name: "Clean up now" })).toBeEnabled();
  },
};

export const RowsPhone: Story = {
  beforeEach: Rows.beforeEach,
  globals: { viewport: { value: "phone", isRotated: false } },
  parameters: {
    viewport: {
      options: { phone: { name: "Phone", styles: { width: "390px", height: "844px" } } },
    },
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const section = await canvas.findByRole("region", { name: "Repository tools" });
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
  globals: RowsPhone.globals,
  parameters: RowsPhone.parameters,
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
  globals: RowsPhone.globals,
  parameters: RowsPhone.parameters,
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
    const items = within(canvas.getByRole("list", { name: "Your tools" })).getAllByRole("listitem");
    await expect(within(items[0]).getByLabelText("Tool")).toHaveFocus();
    // Long paths and log lines wrap or scroll in their own box, never the page.
    await expect(document.documentElement.scrollWidth).toBeLessThanOrEqual(window.innerWidth);
  },
};
