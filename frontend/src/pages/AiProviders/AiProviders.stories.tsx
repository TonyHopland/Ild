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
  customMcpServersJson: '{"docs":{"command":"docs-mcp"}}',
  createdAt: "2026-01-01T00:00:00Z",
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
    model: "sonnet",
    effectiveModel: "sonnet",
    customMcpServersJson: '{"browser":{"command":"browser-mcp"}}',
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
    spyOn(aiProviderService, "getAll").mockResolvedValue([provider]);
    spyOn(aiAgentService, "getAll").mockResolvedValue(agents);
    spyOn(agentAdapterService, "getAdapters").mockResolvedValue([
      {
        type: "claude-code",
        modelSupport: "Optional" as AdapterModelSupport,
        displayName: "Claude Code",
        cliAuth: null,
      },
    ]);
    spyOn(agentAdapterService, "getConfigSchema").mockResolvedValue([
      {
        name: "customMcpServersJson",
        label: "Custom MCP servers (JSON)",
        type: ConfigFieldType.Textarea,
        required: false,
        defaultValue: null,
        description: "",
        options: null,
      },
    ]);
    spyOn(aiAgentService, "preview").mockResolvedValue({
      model: "sonnet",
      customMcpServersJson: '{"docs":{"command":"docs-mcp"},"browser":{"command":"browser-mcp"}}',
      extraArgs: null,
      opencodeConfigJson: null,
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
  for (const button of within(card).getAllByRole("button")) {
    await expect(button.getBoundingClientRect().right).toBeLessThanOrEqual(window.innerWidth);
  }
};

const agentForm: Story["play"] = async ({ canvasElement }) => {
  const canvas = within(canvasElement);
  const row = await canvas.findByRole("group", { name: "Sonnet with the browser tools" });
  await userEvent.click(within(row).getByRole("button", { name: "Edit" }));
  const result = await canvas.findByTestId("result-customMcpServersJson");
  await waitFor(() => expect(result.textContent).toContain("browser-mcp"));
  await fitsWidth(canvasElement.querySelector(".modal-content")!);
};

export const List: Story = { ...viewport("desktop", 1440, 900), play: list };

export const ListNarrow: Story = { ...viewport("phone", 390, 844), play: list };

export const AgentForm: Story = { ...viewport("desktop", 1440, 900), play: agentForm };

export const AgentFormNarrow: Story = { ...viewport("phone", 390, 844), play: agentForm };
