import { useState } from "react";
import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, fn, userEvent, waitFor, within } from "storybook/test";
import type { AiProvider } from "../types";
import { CHAT_PERMISSIONS } from "../utils/actorPermissions";
import ChatSettings from "./ChatSettings";
import { ChatStart } from "./ChatWorkspace";
import "./ChatBubble.css";

const provider = (id: string, name: string, isDefault = false): AiProvider => ({
  id,
  name,
  type: "OpenAI",
  baseUrl: "",
  apiKey: "",
  model: "gpt",
  isDefault,
  parallelism: 1,
  createdAt: "2026-01-01T00:00:00Z",
});

const providers = [provider("p1", "Primary provider", true), provider("p2", "Backup")];

const settings = (
  <ChatSettings
    midChat={false}
    permissions={CHAT_PERMISSIONS}
    items={[]}
    repositories={false}
    onRepositoriesChange={fn()}
    onPermissions={fn()}
    overrideItemPermissions={false}
    onOverrideChange={fn()}
    onAdd={fn()}
    onRemove={fn()}
  />
);

/** The frame the bubble or the chat page gives the new chat. */
const framed = (width: number) => (Story: () => React.ReactElement) => (
  <div style={{ width, height: 420, display: "flex", border: "1px solid #3d3d5c" }}>{Story()}</div>
);

const meta = {
  title: "Chat/ChatStart",
  component: ChatStart,
  decorators: [framed(420)],
  args: {
    settings,
    providers,
    providersLoaded: true,
    providerId: "p1",
    onProviderChange: fn(),
    error: null,
    starting: false,
    onStart: fn(async () => true),
  },
} satisfies Meta<typeof ChatStart>;

export default meta;
type Story = StoryObj<typeof meta>;

/** The composer sits at the bottom of the frame, inside the viewport. */
const composerInViewport = async (canvasElement: HTMLElement) => {
  const box = within(canvasElement).getByRole("textbox", { name: "Chat message" });
  const rect = box.getBoundingClientRect();
  await expect(rect.top).toBeGreaterThanOrEqual(0);
  await expect(rect.bottom).toBeLessThanOrEqual(window.innerHeight);
  await expect(rect.right).toBeLessThanOrEqual(window.innerWidth);
  const send = within(canvasElement).getByRole("button", { name: "Send" }).getBoundingClientRect();
  await expect(send.right).toBeLessThanOrEqual(window.innerWidth);
};

/** An empty transcript and the message box, the settings folded away. */
export const Empty: Story = {
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(
      canvasElement.querySelector<HTMLDetailsElement>("details.chat-settings")!.open,
    ).toBe(false);
    await expect(canvas.getByRole("combobox", { name: "AI provider" })).toHaveValue("p1");
    await expect(canvas.queryByRole("button", { name: "Start chat" })).toBeNull();
    await composerInViewport(canvasElement);
  },
};

/** The settings open over the empty transcript and stay inside the frame. */
export const SettingsOpen: Story = {
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await userEvent.click(canvas.getByText("Chat settings"));
    const details = canvasElement.querySelector<HTMLDetailsElement>("details.chat-settings")!;
    await expect(details.open).toBe(true);
    const stage = canvasElement.querySelector(".chat-panel-stage")!.getBoundingClientRect();
    const layer = getComputedStyle(details, "::details-content");
    const toggleRow = details.querySelector("summary")!.getBoundingClientRect().height;
    await expect(parseFloat(layer.height)).toBeLessThanOrEqual(stage.height - toggleRow + 1);
    const box = canvas.getByRole("textbox", { name: "Chat message" }).getBoundingClientRect();
    await expect(box.top).toBeGreaterThanOrEqual(stage.bottom);
    await composerInViewport(canvasElement);
  },
};

/** Without providers there is no message box, only a way to set one up. */
export const NoProviders: Story = {
  args: { providers: [], providerId: "" },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByRole("link", { name: "Set one up" })).toBeVisible();
    await expect(canvas.queryByRole("textbox", { name: "Chat message" })).toBeNull();
  },
};

/** A bubble's narrowest width: the provider picker shrinks and the row stays inside the frame. */
export const NarrowBubble: Story = {
  decorators: [framed(320)],
  play: async ({ canvasElement }) => {
    await composerInViewport(canvasElement);
    const row = canvasElement.querySelector(".chat-input-row")!;
    await expect(row.scrollWidth).toBeLessThanOrEqual(row.clientWidth);
  },
};

/** The chat could not be started: the draft stays and the error shows above it. */
export const FailedStart: Story = {
  render: (args) => {
    const [error, setError] = useState<string | null>(null);
    return (
      <ChatStart
        {...args}
        error={error}
        onStart={async () => {
          setError("No capacity for another chat.");
          return false;
        }}
      />
    );
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const box = canvas.getByRole("textbox", { name: "Chat message" });
    await userEvent.type(box, "Keep this draft");
    await userEvent.click(canvas.getByRole("button", { name: "Send" }));
    await waitFor(() => expect(canvas.getByRole("alert")).toHaveTextContent("No capacity"));
    await expect(box).toHaveValue("Keep this draft");
    await composerInViewport(canvasElement);
  },
};
