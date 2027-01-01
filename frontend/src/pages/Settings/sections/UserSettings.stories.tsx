import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, spyOn, userEvent, within } from "storybook/test";
import "../Settings.css";
import UserSettings from "./UserSettings";
import { AuthContext } from "../../../hooks/useAuth";
import { authService, settingsService } from "../../../services/auth";

const meta = {
  title: "Settings/UserSettings",
  component: UserSettings,
  beforeEach: () => {
    spyOn(authService, "getSessions").mockResolvedValue([]);
    spyOn(settingsService, "get").mockResolvedValue({ key: "session", value: "30" });
  },
} satisfies Meta<typeof UserSettings>;

export default meta;
type Story = StoryObj<typeof meta>;

async function changePassword(canvasElement: HTMLElement, confirm: string) {
  const canvas = within(canvasElement);
  await userEvent.type(canvas.getByLabelText("Current password"), "the-old-password");
  await userEvent.type(canvas.getByLabelText("New password"), "a-much-longer-password");
  await userEvent.type(canvas.getByLabelText("Confirm new password"), confirm);
  await userEvent.click(canvas.getByRole("button", { name: "Change password" }));
  return canvas;
}

export const EnvironmentPassword: Story = {
  decorators: [
    (Story) => (
      <AuthContext.Consumer>
        {(auth) => (
          <AuthContext.Provider
            value={{ ...auth!, user: { ...auth!.user!, usesEnvironmentPassword: true } }}
          >
            <Story />
          </AuthContext.Provider>
        )}
      </AuthContext.Consumer>
    ),
  ],
};

export const PasswordChanged: Story = {
  beforeEach: () => {
    spyOn(authService, "changePassword").mockResolvedValue(undefined);
  },
  play: async ({ canvasElement }) => {
    const canvas = await changePassword(canvasElement, "a-much-longer-password");
    await expect(await canvas.findByText(/other sessions were signed out/)).toBeVisible();
  },
};

export const WrongCurrentPassword: Story = {
  beforeEach: () => {
    spyOn(authService, "changePassword").mockRejectedValue({
      status: 400,
      message: "The current password is wrong.",
    });
  },
  play: async ({ canvasElement }) => {
    const canvas = await changePassword(canvasElement, "a-much-longer-password");
    await expect(await canvas.findByRole("alert")).toHaveTextContent(
      "The current password is wrong.",
    );
  },
};
