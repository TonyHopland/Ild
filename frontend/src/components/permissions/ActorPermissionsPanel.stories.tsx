import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { expect, fn, spyOn, userEvent, within } from "storybook/test";
import ActorPermissionsPanel from "./ActorPermissionsPanel";
import { workItemService } from "../../services/auth";
import type { ActorPermissions, ChatListedItem, WorkItem } from "../../types";
import { WorkItemStatus } from "../../types";
import {
  ACTOR_FIXED_LINES,
  CHAT_PERMISSIONS,
  GRANT_PERMISSIONS,
} from "../../utils/actorPermissions";
import "../ChatBubble.css";

const selectedItems: ChatListedItem[] = Array.from({ length: 4 }, (_, i) => ({
  workItemId: `wi-${i + 1}`,
  title: `Selected work item ${i + 1} with a title long enough to wrap in a narrow panel`,
  status: "InProgress",
  gone: i === 3,
}));

/** Keeps what is picked, so a story can be driven by hand and by its play function. */
function Stateful(args: React.ComponentProps<typeof ActorPermissionsPanel>) {
  const [value, setValue] = useState<ActorPermissions>(args.value);
  const [items, setItems] = useState<ChatListedItem[]>(args.items ?? []);
  return (
    <ActorPermissionsPanel
      {...args}
      value={value}
      onChange={(next) => {
        args.onChange(next);
        setValue(next);
      }}
      items={items}
      onAddItem={(item) =>
        setItems((prev) => [
          ...prev,
          { workItemId: item.id, title: item.title, status: item.status, gone: false },
        ])
      }
      onRemoveItem={(id) => setItems((prev) => prev.filter((i) => i.workItemId !== id))}
    />
  );
}

const meta = {
  title: "Permissions/ActorPermissionsPanel",
  component: ActorPermissionsPanel,
  decorators: [(Story) => <div style={{ width: 420 }}>{Story()}</div>],
  args: { value: CHAT_PERMISSIONS, onChange: fn(), items: [] },
  render: (args) => <Stateful {...args} />,
  beforeEach: () => {
    spyOn(workItemService, "getPage").mockResolvedValue({
      items: [{ id: "wi-100", title: "A match", status: WorkItemStatus.Backlog } as WorkItem],
      total: 1,
    });
  },
} satisfies Meta<typeof ActorPermissionsPanel>;

export default meta;
type Story = StoryObj<typeof meta>;

export const ChatDefaults: Story = {};

export const GrantAllOff: Story = { args: { value: GRANT_PERMISSIONS } };

export const SelectedWithItems: Story = {
  args: {
    value: { ...CHAT_PERMISSIONS, manageRuns: "allow", scope: "selected" },
    items: selectedItems,
  },
};

export const SelectedWithoutList: Story = {
  args: {
    value: { ...CHAT_PERMISSIONS, scope: "selected" },
    onAddItem: undefined,
    onRemoveItem: undefined,
    selectedNote: "Each chat starts with an empty list; add items in the chat's settings.",
  },
  render: (args) => <ActorPermissionsPanel {...args} />,
};

/** A chat's override of work item permissions, off by default with its warning, and on. */
export const OverrideOff: Story = {
  args: { onOverrideChange: fn() },
  play: async ({ canvasElement, args }) => {
    const canvas = within(canvasElement);
    const toggle = canvas.getByRole("checkbox", { name: "Override work item permissions" });
    await expect((toggle as HTMLInputElement).checked).toBe(false);
    await expect(canvas.getByText(/lets the chat merge and comment without asking/)).toBeTruthy();
    await userEvent.click(toggle);
    await expect(args.onOverrideChange).toHaveBeenCalledWith(true);
    const panel = canvasElement.querySelector(".permissions-panel")!;
    await expect(panel.scrollWidth).toBeLessThanOrEqual(panel.clientWidth);
  },
};

export const OverrideOn: Story = {
  args: {
    value: { ...CHAT_PERMISSIONS, manageRuns: "allow" },
    overrideItemPermissions: true,
    onOverrideChange: fn(),
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const toggle = canvas.getByRole("checkbox", { name: "Override work item permissions" });
    await expect((toggle as HTMLInputElement).checked).toBe(true);
    await expect(canvas.getByText(/even when the item's own permission says Ask/)).toBeTruthy();
  },
};

export const Disabled: Story = { args: { disabled: true } };

export const Narrow: Story = {
  args: { value: { ...CHAT_PERMISSIONS, scope: "selected" }, items: selectedItems },
  decorators: [(Story) => <div style={{ width: 260 }}>{Story()}</div>],
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    for (const line of ACTOR_FIXED_LINES) {
      const text = canvas.getByText(line);
      await expect(text.scrollWidth).toBeLessThanOrEqual(text.clientWidth);
    }
  },
};

/** The picker shows only for Selected, and a choice changes the line saying what it means. */
export const ChoosingScopeAndStates: Story = {
  play: async ({ canvasElement, args }) => {
    const canvas = within(canvasElement);
    await expect(canvas.queryByRole("searchbox")).toBeNull();
    const control = within(canvas.getByRole("radiogroup", { name: "Manage runs" }));
    await userEvent.click(control.getByLabelText("Allow"));
    await expect(args.onChange).toHaveBeenLastCalledWith({
      ...CHAT_PERMISSIONS,
      manageRuns: "allow",
    });
    await expect(canvas.getByText(/Starting a run spends AI provider money/)).toBeTruthy();
    await userEvent.click(
      within(canvas.getByRole("radiogroup", { name: "Scope" })).getByLabelText("Selected"),
    );
    await expect(canvas.getByRole("searchbox", { name: "Search work items to add" })).toBeTruthy();
    const panel = canvasElement.querySelector(".permissions-panel")!;
    await expect(panel.scrollWidth).toBeLessThanOrEqual(panel.clientWidth);
  },
};
