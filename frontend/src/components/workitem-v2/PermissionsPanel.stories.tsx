import { useState } from "react";
import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, userEvent, within } from "storybook/test";
import PermissionsPanel from "./PermissionsPanel";
import type { WorkItemPermissions } from "../../types";
import { DEFAULT_WORK_ITEM_PERMISSIONS } from "../../utils/permissions";

const defaults = DEFAULT_WORK_ITEM_PERMISSIONS;

/** Holds the value the way a form does, so a click changes what the panel shows. */
function Hosted(props: {
  value: WorkItemPermissions;
  defaults?: WorkItemPermissions;
  disabled?: boolean;
}) {
  const [value, setValue] = useState(props.value);
  return <PermissionsPanel {...props} value={value} onChange={setValue} />;
}

const meta = {
  title: "WorkItem/PermissionsPanel",
  component: PermissionsPanel,
  render: (args) => <Hosted value={args.value} defaults={args.defaults} disabled={args.disabled} />,
  args: { value: defaults, defaults, onChange: () => {} },
} satisfies Meta<typeof PermissionsPanel>;

export default meta;
type Story = StoryObj<typeof meta>;

/** Every permission at the repository's default: nothing is marked and there is nothing to reset. */
export const AllDefaults: Story = {
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getAllByRole("radiogroup")).toHaveLength(5);
    await expect(canvas.queryByText(/differs from repository default/)).toBeNull();
    await expect(canvas.queryByRole("button", { name: /Reset/ })).toBeNull();
  },
};

/** Two values differ from the repository: each says so and can be reset, and so can all at once. */
export const SomeDiffer: Story = {
  args: { value: { ...defaults, merge: "allow", edit: "allow" } },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getAllByText(/differs from repository default/)).toHaveLength(2);

    await userEvent.click(canvas.getByRole("button", { name: "Reset Merge to Ask" }));
    await expect(canvas.getAllByText(/differs from repository default/)).toHaveLength(1);
    await expect(
      within(canvas.getByRole("radiogroup", { name: "Merge" })).getByRole("radio", { name: "Ask" }),
    ).toBeChecked();

    await userEvent.click(canvas.getByRole("button", { name: "Reset all" }));
    await expect(canvas.queryByText(/differs from repository default/)).toBeNull();
  },
};

/** Without defaults, as on the repository's own page, there is nothing to differ from. */
export const RepositorySettings: Story = {
  args: { defaults: undefined },
  play: async ({ canvasElement }) => {
    await expect(within(canvasElement).queryByRole("button", { name: /Reset/ })).toBeNull();
  },
};

/** While a change is being saved nothing can be pressed. */
export const DisabledWhileSaving: Story = {
  args: { value: { ...defaults, merge: "allow" }, disabled: true },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    for (const radio of canvas.getAllByRole("radio")) await expect(radio).toBeDisabled();
    await expect(canvas.getByRole("button", { name: "Reset all" })).toBeDisabled();
  },
};

/** The overview column of a narrow dialog: the lines wrap and nothing runs off the side. */
export const Narrow: Story = {
  args: { value: { ...defaults, merge: "allow", prComments: "ask", issueComments: "allow" } },
  decorators: [
    (Story) => (
      <div style={{ width: 240 }} data-testid="narrow">
        <Story />
      </div>
    ),
  ],
  play: async ({ canvasElement }) => {
    const box = within(canvasElement).getByTestId("narrow");
    await expect(box.scrollWidth).toBeLessThanOrEqual(box.clientWidth);
  },
};

/** A save is in flight: choices are ignored and marked aria-disabled, but keep keyboard focus. */
export const Saving: Story = {
  render: () => (
    <PermissionsPanel
      value={{ ...defaults, merge: "allow" }}
      defaults={defaults}
      busy
      onChange={() => {}}
    />
  ),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const allow = within(canvas.getByRole("radiogroup", { name: "Edit" })).getByRole("radio", {
      name: "Allow",
    });
    allow.focus();
    await expect(allow).not.toBeDisabled();
    await expect(allow).toHaveAttribute("aria-disabled", "true");
    await expect(allow).toHaveFocus();
  },
};
