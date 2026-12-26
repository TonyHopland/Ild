import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, fn, userEvent, within } from "storybook/test";
import MissingDetailsDialog from "./MissingDetailsDialog";
import { missingDetails } from "../../test-fixtures/missingDetails";

const duplicates = [
  {
    address: "git.example.com/example/docs",
    repositories: [
      { id: "r3", name: "docs" },
      { id: "r4", name: "docs-copy" },
    ],
  },
];
const manyItems = {
  total: 52,
  items: Array.from({ length: 50 }, (_, i) => ({
    id: `${i + 100}`,
    title: "Remove the export button from every page that shows the table",
  })),
};
const names = {
  loops: [
    { name: "Feature loop", items: 12 },
    { name: "a-loop-that-somebody-gave-a-rather-long-name-without-spaces", items: 1 },
  ],
  agents: [{ name: "Max", items: 2 }],
};
const repositories = [
  { id: "r1", name: "ild-web", address: "github.com/example/ild-web", items: 41 },
  {
    id: "r2",
    name: "a-repository-with-a-rather-long-name",
    address: "dev.azure.com/example-org/a-project-with-a-long-name/a-repository",
    items: 1,
  },
];

const meta = {
  title: "Pages/Repositories/Fill in missing details",
  component: MissingDetailsDialog,
  args: {
    preview: missingDetails({ total: 42, repositories, ...names }),
    onFill: fn(async () => 42),
    onClose: fn(),
  },
} satisfies Meta<typeof MissingDetailsDialog>;

export default meta;
type Story = StoryObj<typeof meta>;

const phone: Partial<Story> = {
  globals: { viewport: { value: "phone" } },
  parameters: {
    viewport: {
      options: { phone: { name: "phone", styles: { width: "390px", height: "844px" } } },
    },
  },
};

const fitsWidth = async (canvasElement: HTMLElement) => {
  const dialog = canvasElement.querySelector(".modal-content")!;
  await expect(dialog.scrollWidth).toBeLessThanOrEqual(dialog.clientWidth);
};

export const ToFillIn: Story = {
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByText(/never on a second ILD/)).toBeVisible();
    await expect(canvas.getByRole("button", { name: "Fill in 42 work items" })).toBeVisible();
  },
};

export const EverythingOnAPhone: Story = {
  ...phone,
  args: {
    preview: missingDetails({
      total: 42,
      repositories,
      ...names,
      duplicates,
      unmapped: manyItems,
      withoutLoop: { total: 1, items: manyItems.items.slice(0, 1) },
    }),
  },
  play: async ({ canvasElement }) => {
    await expect(within(canvasElement).getByText("And 2 more.")).toBeInTheDocument();
    await fitsWidth(canvasElement);
  },
};

export const OnlyLoops: Story = {
  args: { preview: missingDetails({ total: 12, loops: names.loops.slice(0, 1) }) },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByRole("heading", { name: "Loops" })).toBeVisible();
    await expect(canvas.queryByRole("heading", { name: "Repository addresses" })).toBeNull();
  },
};

export const OnlyThingsToSortOut: Story = {
  args: { preview: missingDetails({ duplicates, unmapped: manyItems }) },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByRole("button", { name: "Close" })).toBeVisible();
    await expect(canvas.queryByRole("button", { name: /^Fill in/ })).toBeNull();
  },
};

export const FewerThanOffered: Story = {
  ...phone,
  args: { onFill: fn(async () => 0) },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await userEvent.click(canvas.getByRole("button", { name: "Fill in 42 work items" }));
    await expect(await canvas.findByRole("status")).toHaveTextContent(
      /^0 of 42 work items filled in\. .*WorkItem Server is older/,
    );
    await fitsWidth(canvasElement);
  },
};

export const Refused: Story = {
  ...phone,
  args: {
    onFill: fn(() => Promise.reject({ message: "The WorkItem Server could not be reached." })),
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await userEvent.click(canvas.getByRole("button", { name: "Fill in 42 work items" }));
    await expect(await canvas.findByRole("alert")).toBeVisible();
    await expect(canvas.getByRole("button", { name: "Fill in 42 work items" })).toBeEnabled();
    await fitsWidth(canvasElement);
  },
};
