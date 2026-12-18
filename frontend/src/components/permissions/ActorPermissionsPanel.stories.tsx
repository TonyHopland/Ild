import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { expect, fn, spyOn, userEvent, within } from "storybook/test";
import ActorPermissionsPanel from "./ActorPermissionsPanel";
import { workItemService } from "../../services/auth";
import type { ActorPermissions, ChatListedItem, WorkItem } from "../../types";
import { WorkItemStatus } from "../../types";
import {
  ACTOR_CLOSING_LINE,
  ACTOR_SCOPE_LINE,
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

/** A chat's override of work item permissions: an Off / Allow switch under Manage runs, Off by default. */
export const OverrideOff: Story = {
  args: { value: { ...CHAT_PERMISSIONS, manageRuns: "allow" }, onOverrideChange: fn() },
  play: async ({ canvasElement, args }) => {
    const canvas = within(canvasElement);
    const group = canvas.getByRole("radiogroup", { name: "Override work item permissions" });
    await expect(within(group).getAllByRole("radio")).toHaveLength(2);
    await expect((within(group).getByLabelText("Off") as HTMLInputElement).checked).toBe(true);
    await expect(
      canvasElement.querySelector(".permissions-option.is-danger.is-selected"),
    ).toBeNull();
    await userEvent.click(within(group).getByLabelText("Allow"));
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
    const group = canvas.getByRole("radiogroup", { name: "Override work item permissions" });
    await expect((within(group).getByLabelText("Allow") as HTMLInputElement).checked).toBe(true);
    const red = canvasElement.querySelector(".permissions-option.is-danger.is-selected")!;
    await expect(red.textContent).toBe("Allow");
    await expect(canvas.getByText(/Manages runs; merges and comments at once/)).toBeTruthy();
  },
};

/** On while Manage runs is Ask: still red and kept, with a few words saying it does nothing yet. */
export const OverrideOnWhileManageRunsAsks: Story = {
  args: { overrideItemPermissions: true, onOverrideChange: fn() },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(
      canvasElement.querySelector(".permissions-option.is-danger.is-selected"),
    ).not.toBeNull();
    await expect(canvas.getByText("No effect unless Manage runs is Allow.")).toBeTruthy();
  },
};

/** A chat's Repositories permission: an Off / Allow row, Off by default. */
export const RepositoriesOff: Story = {
  args: { onRepositoriesChange: fn() },
  play: async ({ canvasElement, args }) => {
    const canvas = within(canvasElement);
    const group = canvas.getByRole("radiogroup", { name: "Repositories" });
    await expect(within(group).getAllByRole("radio")).toHaveLength(2);
    await expect((within(group).getByLabelText("Off") as HTMLInputElement).checked).toBe(true);
    await expect(canvas.getByText("Cannot clone repositories.")).toBeTruthy();
    await userEvent.click(within(group).getByLabelText("Allow"));
    await expect(args.onRepositoriesChange).toHaveBeenCalledWith(true);
  },
};

export const RepositoriesAllow: Story = {
  args: { repositories: true, onRepositoriesChange: fn() },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const group = canvas.getByRole("radiogroup", { name: "Repositories" });
    await expect((within(group).getByLabelText("Allow") as HTMLInputElement).checked).toBe(true);
    await expect(canvas.getByText("Clones any repository into the chat's folder.")).toBeTruthy();
  },
};

/** A grant has no Repositories row: only a chat, which passes a handler, does. */
export const GrantHasNoRepositoriesRow: Story = {
  args: { value: GRANT_PERMISSIONS },
  play: async ({ canvasElement }) => {
    await expect(
      within(canvasElement).queryByRole("radiogroup", { name: "Repositories" }),
    ).toBeNull();
  },
};

/** A phone: no sideways scrolling, and each option of the switch is easy to press. */
export const OverridePhoneWidth: Story = {
  args: {
    value: { ...CHAT_PERMISSIONS, manageRuns: "allow", scope: "selected" },
    items: selectedItems,
    overrideItemPermissions: true,
    onOverrideChange: fn(),
  },
  decorators: [(Story) => <div style={{ width: 340 }}>{Story()}</div>],
  play: async ({ canvasElement }) => {
    const panel = canvasElement.querySelector(".permissions-panel")!;
    await expect(panel.scrollWidth).toBeLessThanOrEqual(panel.clientWidth);
    await expect(document.documentElement.scrollWidth).toBeLessThanOrEqual(
      document.documentElement.clientWidth,
    );
    const group = within(canvasElement).getByRole("radiogroup", {
      name: "Override work item permissions",
    });
    for (const option of Array.from(group.querySelectorAll("label"))) {
      await expect(option.getBoundingClientRect().height).toBeGreaterThanOrEqual(24);
      await expect(option.getBoundingClientRect().width).toBeGreaterThanOrEqual(24);
    }
  },
};

export const Disabled: Story = { args: { disabled: true } };

export const Narrow: Story = {
  args: { value: { ...CHAT_PERMISSIONS, scope: "selected" }, items: selectedItems },
  decorators: [(Story) => <div style={{ width: 260 }}>{Story()}</div>],
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    for (const line of [ACTOR_SCOPE_LINE, ACTOR_CLOSING_LINE]) {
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
