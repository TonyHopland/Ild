import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, spyOn, userEvent, within } from "storybook/test";
import Repositories from "./index";
import { packageFeedService, remoteProviderService, repositoryService } from "../../services/auth";
import { WorkItemStatus, type RemoteProvider, type Repository } from "../../types";
import { missingDetails } from "../../test-fixtures/missingDetails";

const repository = (id: string, name: string, extra: Partial<Repository>): Repository => ({
  id,
  name,
  remoteProviderId: "p1",
  cloneUrl: `https://git.example.com/example/${name}.git`,
  address: `git.example.com/example/${name}`,
  otherAddresses: [],
  defaultBranch: "main",
  worktreesPath: null,
  defaultIntakeStatus: WorkItemStatus.Backlog,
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
    ] as RemoteProvider[]);
    spyOn(repositoryService, "getEvery").mockResolvedValue([
      repository("r1", "ild-web", {
        otherAddresses: [
          "github.com/example/ild-web",
          "dev.azure.com/example-org/a-project-with-a-long-name/ild-web",
        ],
      }),
      repository("r2", "local-copy", { cloneUrl: "/srv/git/local-copy", address: null }),
    ]);
    spyOn(repositoryService, "getPreviewEnv").mockResolvedValue("");
    spyOn(repositoryService, "getMissingDetails").mockResolvedValue(
      missingDetails({
        total: 3,
        repositories: [
          { id: "r1", name: "ild-web", address: "git.example.com/example/ild-web", items: 3 },
        ],
      }),
    );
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

export const ListOnAPhone: Story = {
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByText(/gives no address/)).toBeVisible();
    await expect(
      await canvas.findByRole("button", { name: "Fill in missing details" }),
    ).toBeVisible();
    await expect(document.documentElement.scrollWidth).toBeLessThanOrEqual(window.innerWidth);
  },
};

const moveTheRepository = async (canvasElement: HTMLElement) => {
  const canvas = within(canvasElement);
  await userEvent.click((await canvas.findAllByRole("button", { name: "Edit" }))[1]);
  const url = canvas.getByLabelText("Clone URL");
  await userEvent.clear(url);
  await userEvent.type(url, "https://git.example.com/moved/ild-web.git");
  await userEvent.click(canvas.getByRole("button", { name: "Update" }));
  return canvas;
};

export const AskingAboutAMove: Story = {
  play: async ({ canvasElement }) => {
    const canvas = await moveTheRepository(canvasElement);
    const question = canvas.getByRole("dialog", { name: /same repository at a new address/ });
    for (const name of ["Cancel", "No, another one", "Yes, the same"]) {
      const { left, right } = within(question)
        .getByRole("button", { name })
        .getBoundingClientRect();
      await expect(left).toBeGreaterThanOrEqual(0);
      await expect(right).toBeLessThanOrEqual(window.innerWidth);
    }
  },
};

export const AddressRefused: Story = {
  play: async ({ canvasElement }) => {
    spyOn(console, "error").mockImplementation(() => {});
    spyOn(repositoryService, "update").mockRejectedValue({
      status: 409,
      message: "The repository 'docs' already has the address git.example.com/moved/ild-web.",
    });
    const canvas = await moveTheRepository(canvasElement);
    await userEvent.click(canvas.getByRole("button", { name: "Yes, the same" }));
    const refusal = await canvas.findByText(/already has the address/);
    await expect(refusal).toBeVisible();
    const update = canvas.getByRole("button", { name: "Update" }).getBoundingClientRect();
    await expect(refusal.getBoundingClientRect().bottom).toBeLessThanOrEqual(update.top);
    await expect(update.bottom).toBeLessThanOrEqual(
      canvasElement.querySelector(".modal-content")!.getBoundingClientRect().bottom,
    );
    await expect(canvas.getByLabelText("Other addresses")).toHaveValue(
      [
        "github.com/example/ild-web",
        "dev.azure.com/example-org/a-project-with-a-long-name/ild-web",
        "git.example.com/example/ild-web",
      ].join("\n"),
    );
  },
};
