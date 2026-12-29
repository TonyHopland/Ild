import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, spyOn, userEvent, waitFor, within } from "storybook/test";
import { agentAdapterService, aiAgentService, aiProviderService } from "../../services/auth";
import { makeAgent } from "../../test-fixtures/aiAgents";
import { AdapterModelSupport, ConfigFieldType, type AiProvider } from "../../types";
import AiProviders from "./index";

const provider: AiProvider = {
  id: "p1",
  name: "Claude",
  type: "claude-code",
  baseUrl: "",
  apiKey: "",
  hasApiKey: true,
  model: "opus",
  parallelism: 3,
  settings: '{"model":"opus","mcpServers":{"docs":{"command":"docs-mcp"}}}',
  createdAt: "2026-01-01T00:00:00Z",
};

const otherProvider: AiProvider = {
  ...provider,
  id: "p2",
  name: "Claude for Sonnet",
  settings: '{"model":"sonnet","mcpServers":{"search":{"command":"search-mcp"}}}',
};

const agents = [
  makeAgent({
    id: "p1",
    name: "Opus",
    providerName: "Claude",
    effectiveModel: "opus",
    isDefault: true,
    tags: ["Thinking"],
  }),
  makeAgent({
    id: "a2",
    aiProviderId: "p1",
    name: "Sonnet with the browser tools",
    providerName: "Claude",
    effectiveModel: "sonnet",
    settings: '{"model":"sonnet","mcpServers":{"browser":{"command":"browser-mcp"}}}',
    tags: ["Fast", "QA", "Review"],
  }),
];

const viewport = (name: string, width: number, height: number) => ({
  globals: { viewport: { value: name } },
  parameters: {
    viewport: {
      options: { [name]: { name, styles: { width: `${width}px`, height: `${height}px` } } },
    },
  },
});

const meta = {
  title: "Pages/AI Providers",
  component: AiProviders,
  beforeEach: () => {
    spyOn(aiProviderService, "getAll").mockResolvedValue([provider, otherProvider]);
    spyOn(aiAgentService, "previewMove").mockResolvedValue({
      changes: [
        "CLI argument added: --effort high",
        "Sign-in: the stored token of 'Claude for Sonnet' is used",
        "Network rule no longer applies: allow api.example.com",
      ],
    });
    spyOn(aiAgentService, "getAll").mockResolvedValue(agents);
    spyOn(aiAgentService, "getUsage").mockResolvedValue({
      uses: ["Chats: 3, such as Release notes", "Loops naming one of its tags: Develop and review"],
      notes: ["What names its tags (Fast, QA, Review) runs on the default agent afterwards"],
    });
    spyOn(agentAdapterService, "getAdapters").mockResolvedValue([
      {
        type: "claude-code",
        modelSupport: "Optional" as AdapterModelSupport,
        displayName: "Claude Code",
        cliAuth: null,
        canSignIn: true,
      },
    ]);
    spyOn(agentAdapterService, "getConfigSchema").mockResolvedValue([
      {
        name: "extraArgs",
        label: "Extra CLI arguments",
        type: ConfigFieldType.Textarea,
        required: false,
        defaultValue: null,
        description: "",
        options: null,
      },
    ]);
    spyOn(aiAgentService, "preview").mockResolvedValue({
      model: "sonnet",
      settings:
        '{"model":"sonnet","mcpServers":{"docs":{"command":"docs-mcp"},"browser":{"command":"browser-mcp"}}}',
      extraArgs: null,
      problems: [],
    });
  },
} satisfies Meta<typeof AiProviders>;

export default meta;
type Story = StoryObj<typeof meta>;

const fitsWidth = async (element: Element) => {
  await expect(element.scrollWidth).toBeLessThanOrEqual(element.clientWidth + 1);
};

const list: Story["play"] = async ({ canvasElement }) => {
  const canvas = within(canvasElement);
  const card = await canvas.findByRole("region", { name: "Claude" });
  await fitsWidth(card);
  // The same action is at the same place on every row, whether or not the row can use it.
  const rows = within(card).getAllByRole("group");
  for (const name of ["Edit", "Configure in CLI", /^More actions/]) {
    const lefts = rows.map((row) =>
      Math.round(within(row).getByRole("button", { name }).getBoundingClientRect().left),
    );
    await expect(new Set(lefts).size).toBe(1);
  }
  for (const button of within(card).getAllByRole("button")) {
    await expect(button.getBoundingClientRect().right).toBeLessThanOrEqual(window.innerWidth);
  }
};

const agentForm: Story["play"] = async ({ canvasElement }) => {
  const canvas = within(canvasElement);
  const row = await canvas.findByRole("group", { name: "Sonnet with the browser tools" });
  await userEvent.click(within(row).getByRole("button", { name: "Edit" }));
  const result = await canvas.findByTestId("result-settings");
  await waitFor(() => expect(result.textContent).toContain("browser-mcp"));
  await fitsWidth(canvasElement.querySelector(".modal-content")!);
};

/** Chooses an item of an agent row's menu. */
const choose = async (canvasElement: HTMLElement, agent: string, item: string) => {
  const canvas = within(canvasElement);
  const row = await canvas.findByRole("group", { name: agent });
  await userEvent.click(
    within(row).getByRole("button", { name: `More actions for agent ${agent}` }),
  );
  await userEvent.click(within(row).getByRole("menuitem", { name: item }));
};

const openMenu: Story["play"] = async ({ canvasElement }) => {
  const canvas = within(canvasElement);
  const row = await canvas.findByRole("group", { name: "Opus" });
  await userEvent.click(within(row).getByRole("button", { name: "More actions for agent Opus" }));
  const menu = within(row).getByRole("menu");
  for (const reason of [
    "Already the default",
    "No other Claude Code provider",
    "Set another default first",
  ])
    await expect(within(menu).getByText(reason)).toBeVisible();
  const { left, right } = menu.getBoundingClientRect();
  await expect(left).toBeGreaterThanOrEqual(0);
  await expect(right).toBeLessThanOrEqual(window.innerWidth);
};

const moveDialog: Story["play"] = async ({ canvasElement }) => {
  const canvas = within(canvasElement);
  await choose(canvasElement, "Sonnet with the browser tools", "Move");
  await canvas.findByText("CLI argument added: --effort high");
  await fitsWidth(canvasElement.querySelector(".modal-content")!);
};

const deleteDialog: Story["play"] = async ({ canvasElement }) => {
  const canvas = within(canvasElement);
  await choose(canvasElement, "Sonnet with the browser tools", "Delete");
  await canvas.findByText("Chats: 3, such as Release notes");
  const dialog = canvasElement.querySelector(".modal-content")!;
  await fitsWidth(dialog);
  // The bullets stay inside the dialog.
  const list = dialog.querySelector("ul")!;
  await expect(parseFloat(getComputedStyle(list).paddingLeft)).toBeGreaterThan(0);
};

export const List: Story = { ...viewport("desktop", 1440, 900), play: list };

export const ListNarrow: Story = { ...viewport("phone", 390, 844), play: list };

/** The default agent's menu. The only other provider is of another type, so it cannot be moved. */
export const OpenMenu: Story = {
  ...viewport("desktop", 1440, 900),
  beforeEach: () => {
    spyOn(aiProviderService, "getAll").mockResolvedValue([provider]);
  },
  play: openMenu,
};

export const OpenMenuNarrow: Story = { ...OpenMenu, ...viewport("phone", 390, 844) };

export const AgentForm: Story = { ...viewport("desktop", 1440, 900), play: agentForm };

export const AgentFormNarrow: Story = { ...viewport("phone", 390, 844), play: agentForm };

export const MoveConfirmation: Story = { ...viewport("desktop", 1440, 900), play: moveDialog };

export const MoveConfirmationNarrow: Story = { ...viewport("phone", 390, 844), play: moveDialog };

export const DeleteConfirmation: Story = { ...viewport("desktop", 1440, 900), play: deleteDialog };

export const DeleteConfirmationNarrow: Story = {
  ...viewport("phone", 390, 844),
  play: deleteDialog,
};

export const LoadFailed: Story = {
  ...viewport("desktop", 1440, 900),
  beforeEach: () => {
    spyOn(aiProviderService, "getAll").mockRejectedValue(new Error("The server did not answer."));
  },
  play: async ({ canvasElement }) => {
    await expect((await within(canvasElement).findByRole("alert")).textContent).toBe(
      "The server did not answer.",
    );
  },
};
