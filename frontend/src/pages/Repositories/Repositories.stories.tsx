import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, spyOn, userEvent, within } from "storybook/test";
import Repositories from "./index";
import { packageFeedService, remoteProviderService, repositoryService } from "../../services/auth";
import type { RemoteProvider, Repository } from "../../types";

const repository = (id: string, name: string, extra: Partial<Repository>): Repository => ({
  id,
  name,
  remoteProviderId: "p1",
  cloneUrl: `https://git.example.com/example/${name}.git`,
  address: `git.example.com/example/${name}`,
  defaultBranch: "main",
  createdAt: "2026-01-01T00:00:00Z",
  ...extra,
});

const meta = {
  title: "Pages/Repositories/Addresses",
  component: Repositories,
  beforeEach: () => {
    spyOn(packageFeedService, "list").mockResolvedValue([]);
    spyOn(remoteProviderService, "getEvery").mockResolvedValue([
      { id: "p1", name: "Forge", type: "Forgejo", baseUrl: "https://git.example.com" },
      { id: "p2", name: "Backlog", type: "AzureDevOps", baseUrl: "https://dev.azure.com" },
    ] as RemoteProvider[]);
    spyOn(repositoryService, "getEvery").mockResolvedValue([
      repository("r1", "ild-web", {}),
      repository("r2", "local-copy", { cloneUrl: "/srv/git/local-copy", address: null }),
    ]);
    spyOn(repositoryService, "getPreviewEnv").mockResolvedValue("");
  },
  globals: { viewport: { value: "phone" } },
  parameters: {
    viewport: {
      options: { phone: { name: "phone", styles: { width: "390px", height: "844px" } } },
    },
  },
} satisfies Meta<typeof Repositories>;

export default meta;
type Story = StoryObj<typeof meta>;

export const AddressRefused: Story = {
  play: async ({ canvasElement }) => {
    spyOn(console, "error").mockImplementation(() => {});
    spyOn(repositoryService, "update").mockRejectedValue({
      status: 409,
      message: "The repository 'docs' already has the address git.example.com/example/docs.",
    });
    const canvas = within(canvasElement);
    await userEvent.click((await canvas.findAllByRole("button", { name: "Edit" }))[1]);
    const url = canvas.getByLabelText("Clone URL");
    await userEvent.clear(url);
    await userEvent.type(url, "https://git.example.com/example/docs.git");
    await userEvent.click(canvas.getByRole("button", { name: "Update" }));
    const refusal = await canvas.findByText(/already has the address/);
    await expect(refusal).toBeVisible();
    const update = canvas.getByRole("button", { name: "Update" }).getBoundingClientRect();
    await expect(refusal.getBoundingClientRect().bottom).toBeLessThanOrEqual(update.top);
    await expect(update.bottom).toBeLessThanOrEqual(
      canvasElement.querySelector(".modal-content")!.getBoundingClientRect().bottom,
    );
  },
};

export const IssuesOnAnotherProvider: Story = {
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await userEvent.click((await canvas.findAllByRole("button", { name: "Edit" }))[1]);
    await expect(canvas.queryByLabelText("Issue project")).toBeNull();
    await userEvent.selectOptions(canvas.getByLabelText("Issues"), "p2");
    const project = canvas.getByLabelText("Issue project");
    await expect(project).toHaveAttribute("placeholder", "organisation/project");
    await expect(project.getBoundingClientRect().right).toBeLessThanOrEqual(
      canvasElement.querySelector(".modal-content")!.getBoundingClientRect().right,
    );
  },
};

export const IssuesHiddenWithOneProvider: Story = {
  beforeEach: () => {
    spyOn(remoteProviderService, "getEvery").mockResolvedValue([
      { id: "p1", name: "Forge", type: "Forgejo", baseUrl: "https://git.example.com" },
    ] as RemoteProvider[]);
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await userEvent.click((await canvas.findAllByRole("button", { name: "Edit" }))[1]);
    await expect(canvas.getByLabelText("Default Branch")).toBeVisible();
    await expect(canvas.queryByLabelText("Issues")).toBeNull();
  },
};
