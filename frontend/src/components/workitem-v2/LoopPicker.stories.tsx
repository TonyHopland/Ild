import { useState } from "react";
import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, userEvent, within } from "storybook/test";
import LoopPicker from "./LoopPicker";
import type { LoopTemplate } from "../../types";

function template(name: string, description: string): LoopTemplate {
  return {
    id: `t-${name}`,
    name,
    description,
    version: 1,
    nodes: [],
    edges: [],
    createdAt: "2025-01-01T00:00:00Z",
    updatedAt: "2025-01-01T00:00:00Z",
    isArchived: false,
  } as unknown as LoopTemplate;
}

const templates = [
  template("Developer", "Plans, implements, tests and opens a pull request."),
  template("Reviewer", "Reads a pull request and leaves review comments."),
  template("Triage", ""),
];

/** Holds the choice the way the form does. */
function Hosted(props: { initial: string; missing?: string | null; error?: string | null }) {
  const [value, setValue] = useState(props.initial);
  return (
    <div style={{ maxWidth: 720 }}>
      <span id="loop-label">Loop</span>
      <LoopPicker
        templates={templates}
        missing={props.missing}
        value={value}
        onChange={setValue}
        error={props.error}
        labelId="loop-label"
      />
    </div>
  );
}

const meta = {
  title: "WorkItem/LoopPicker",
  component: LoopPicker,
  render: (args) => <Hosted initial={args.value} missing={args.missing} error={args.error} />,
  args: { templates, value: "", onChange: () => {}, labelId: "loop-label" },
} satisfies Meta<typeof LoopPicker>;

export default meta;
type Story = StoryObj<typeof meta>;

/** Nothing chosen: clicking a card selects it and unselects the other. */
export const Unselected: Story = {
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getAllByRole("radio")).toHaveLength(3);
    await userEvent.click(canvas.getByRole("radio", { name: /Reviewer/ }));
    await expect(canvas.getByRole("radio", { name: /Reviewer/ })).toBeChecked();
    await userEvent.click(canvas.getByRole("radio", { name: /Developer/ }));
    await expect(canvas.getByRole("radio", { name: /Reviewer/ })).not.toBeChecked();
  },
};

export const Preselected: Story = {
  args: { value: "Developer" },
  play: async ({ canvasElement }) => {
    await expect(within(canvasElement).getByRole("radio", { name: /Developer/ })).toBeChecked();
  },
};

/** The item keeps a loop this ILD does not have unless another is picked. */
export const NotOnThisIld: Story = {
  args: { value: "Fast", missing: "Fast" },
  play: async ({ canvasElement }) => {
    const card = within(canvasElement).getByRole("radio", { name: /Fast \(not on this ILD\)/ });
    await expect(card).toBeChecked();
  },
};

export const Missing: Story = {
  args: { error: "Pick the loop that runs it." },
  play: async ({ canvasElement }) => {
    await expect(within(canvasElement).getByText("Pick the loop that runs it.")).toBeVisible();
  },
};
