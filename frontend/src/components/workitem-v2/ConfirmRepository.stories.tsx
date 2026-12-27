import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, fn, spyOn, userEvent, within } from "storybook/test";
import { workItemService } from "../../services/auth";
import type { RepositoryQuestion } from "../../types";
import ConfirmRepository from "./ConfirmRepository";

const question: RepositoryQuestion = {
  address: null,
  suggestedRepositoryId: "repo-2",
  otherItems: 12,
  otherIlds: true,
  repositories: [
    { id: "repo-1", name: "docs", address: "git.example.com/example/docs" },
    {
      id: "repo-2",
      name: "ild-web",
      address: "dev.azure.com/example-org/a-project-with-a-long-name/ild-web",
    },
    { id: "repo-3", name: "local-copy", address: null },
  ],
};

const asks = (more: Partial<RepositoryQuestion>) => () => {
  spyOn(workItemService, "getRepositoryQuestion").mockResolvedValue({ ...question, ...more });
};

const meta = {
  title: "WorkItem/ConfirmRepository",
  component: ConfirmRepository,
  args: { workItemId: "wi-1", active: true, onConfirmed: fn(async () => true) },
  decorators: [
    (Story) => (
      <div style={{ width: 340 }}>
        <Story />
      </div>
    ),
  ],
  beforeEach: asks({}),
} satisfies Meta<typeof ConfirmRepository>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Suggested: Story = {
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByRole("combobox")).toHaveValue("repo-2");
    await expect(canvas.getByText(/12 other work items/)).toBeVisible();
    await expect(canvas.getByText(/leave the item for the ILD that has it/)).toBeVisible();
    const form = canvas.getByRole("form");
    await expect(form.scrollWidth).toBeLessThanOrEqual(form.clientWidth);
  },
};

export const OnlyThisIld: Story = {
  beforeEach: asks({ otherIlds: false }),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByRole("combobox")).toHaveValue("repo-2");
    await expect(canvas.queryByText(/ILD/)).toBeNull();
  },
};

export const NothingSuggested: Story = {
  beforeEach: asks({ suggestedRepositoryId: null, otherItems: 0, otherIlds: false }),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByRole("combobox")).toHaveDisplayValue("Choose a repository");
    await expect(canvas.getByRole("option", { name: /local-copy \(no address/ })).toBeDisabled();
    await expect(canvas.getByRole("button", { name: "Confirm" })).toBeDisabled();
    await expect(canvas.queryByText(/leave the item/)).toBeNull();
  },
};

export const AddressNotHere: Story = {
  beforeEach: asks({
    address: "git.example.com/example-org/a-repository-that-was-renamed-since/ild-web",
    suggestedRepositoryId: null,
    otherItems: 2,
  }),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByText(/renamed-since/)).toBeVisible();
    await expect(canvas.getByRole("combobox")).toHaveDisplayValue("Choose a repository");
    await expect(canvas.getByText(/changes the address of 2 other work items/)).toBeVisible();
    await expect(canvas.getByText(/counts for the other ILDs too/)).toBeVisible();
    await expect(canvas.getByRole("link", { name: /Settings → Repositories/ })).toHaveAttribute(
      "href",
      "/settings/repositories",
    );
    const form = canvas.getByRole("form");
    await expect(form.scrollWidth).toBeLessThanOrEqual(form.clientWidth);
  },
};

export const Refused: Story = {
  play: async ({ canvasElement, args }) => {
    const confirm = spyOn(workItemService, "confirmRepository").mockRejectedValue({
      status: 503,
      message: "WorkItem Server unreachable",
    });
    const canvas = within(canvasElement);
    await userEvent.selectOptions(await canvas.findByRole("combobox"), "repo-1");
    await userEvent.click(canvas.getByRole("button", { name: "Confirm" }));
    await expect(await canvas.findByRole("alert")).toHaveTextContent("WorkItem Server unreachable");
    await expect(confirm).toHaveBeenCalledWith("wi-1", "repo-1", null);
    await expect(canvas.getByRole("combobox")).toHaveValue("repo-1");
    await expect(args.onConfirmed).not.toHaveBeenCalled();
  },
};
