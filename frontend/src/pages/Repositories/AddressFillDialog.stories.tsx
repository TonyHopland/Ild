import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, fn, userEvent, within } from "storybook/test";
import AddressFillDialog from "./AddressFillDialog";

const duplicates = [
  {
    address: "git.example.com/example/docs",
    repositories: [
      { id: "r3", name: "docs" },
      { id: "r4", name: "docs-copy" },
    ],
  },
];
const unmapped = {
  total: 52,
  items: Array.from({ length: 50 }, (_, i) => ({
    id: `${i + 100}`,
    title: "Remove the export button from every page that shows the table",
  })),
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
  title: "Pages/Repositories/Fill in addresses",
  component: AddressFillDialog,
  args: {
    preview: { total: 42, repositories, duplicates: [], unmapped: { total: 0, items: [] } },
    onFill: fn(async () => 42),
    onClose: fn(),
  },
} satisfies Meta<typeof AddressFillDialog>;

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
  args: { preview: { total: 42, repositories, duplicates, unmapped } },
  play: async ({ canvasElement }) => {
    await expect(within(canvasElement).getByText("And 2 more.")).toBeInTheDocument();
    await fitsWidth(canvasElement);
  },
};

export const OnlyThingsToSortOut: Story = {
  args: { preview: { total: 0, repositories: [], duplicates, unmapped } },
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
      /^0 of 42 work items got a repository address\. .*WorkItem Server is older/,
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
