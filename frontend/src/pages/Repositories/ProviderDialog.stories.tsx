import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, spyOn, within } from "storybook/test";
import ProviderDialog from "./ProviderDialog";
import { remoteProviderService } from "../../services/auth";

const meta = {
  title: "Pages/Repositories/ProviderDialog",
  component: ProviderDialog,
  args: {
    onClose: () => {},
    onSaved: async () => {},
  },
  beforeEach: () => {
    spyOn(remoteProviderService, "getAvailableTypes").mockResolvedValue([
      { type: "AzureDevOps" },
      { type: "Forgejo" },
      { type: "GitHub" },
    ]);
  },
} satisfies Meta<typeof ProviderDialog>;

export default meta;
type Story = StoryObj<typeof meta>;

export const New: Story = {
  args: { provider: null },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await canvas.findByRole("option", { name: "GitHub" });
    await expect(canvas.getByLabelText("API Key")).toHaveValue("");
  },
};

export const Edit: Story = {
  args: {
    provider: {
      id: "p1",
      name: "Forge",
      type: "Forgejo",
      baseUrl: "https://git.example.com",
      apiKey: "***",
      hasApiKey: true,
      isDefault: false,
      commitName: "Ada Lovelace",
      commitEmail: "ada@example.test",
      createdAt: "2026-01-01T00:00:00Z",
    },
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await canvas.findByRole("option", { name: "GitHub" });
    await expect(canvas.getByLabelText("API Key")).toHaveAttribute("placeholder", "(unchanged)");
    await expect(canvas.getByLabelText("Commit name (optional)")).toHaveValue("Ada Lovelace");
    const hint = canvas.getByText("Leave both empty to use the commit identity from Settings.");
    await expect(parseFloat(getComputedStyle(hint).fontSize)).toBeLessThan(
      parseFloat(getComputedStyle(canvas.getByLabelText("API Key")).fontSize),
    );
  },
};
