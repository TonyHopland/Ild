import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, fireEvent, spyOn, userEvent, within } from "storybook/test";
import { preferencesService } from "../../../services/auth";
import { serializeTheme } from "../../../theme/themeChoice";
import { presetOf } from "../../../theme/themes";
import {
  PreferenceKeys,
  clearPreferences,
  loadPreferences,
  seedPreferences,
} from "../../../utils/userPreferences";
import AppearanceSettings from "./AppearanceSettings";
import "../Settings.css";

const meta = {
  title: "Settings/Appearance",
  component: AppearanceSettings,
  beforeEach: () => {
    seedPreferences();
    return () => seedPreferences();
  },
} satisfies Meta<typeof AppearanceSettings>;

export default meta;

type Story = StoryObj<typeof meta>;

export const Picker: Story = {};

export const CustomChosen: Story = {
  beforeEach: () => {
    const base = presetOf("forest")!;
    seedPreferences({
      [PreferenceKeys.Theme]: serializeTheme({
        preset: "custom",
        base: base.id,
        colors: { ...base.colors, accent: "#8a3fb0" },
      }),
    });
  },
};

export const Editor: Story = {
  play: async ({ canvasElement }) => {
    await userEvent.click(within(canvasElement).getByText("Customize colours"));
  },
};

export const LowContrast: Story = {
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await userEvent.click(canvas.getByText("Customize colours"));
    await fireEvent.input(canvas.getByLabelText("Text"), { target: { value: "#33333f" } });
    await expect(await canvas.findByRole("alert")).toHaveTextContent("hard to read");
  },
};

export const NotRead: Story = {
  beforeEach: async () => {
    spyOn(preferencesService, "getAll").mockRejectedValue(new Error("offline"));
    spyOn(console, "error").mockImplementation(() => {});
    clearPreferences();
    await loadPreferences();
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByText(/could not be read/)).toBeVisible();
    await expect(canvas.queryByRole("button")).toBeNull();
  },
};
