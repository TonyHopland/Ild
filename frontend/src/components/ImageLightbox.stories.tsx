import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, fn, userEvent, waitFor, within } from "storybook/test";
import ImageLightbox from "./ImageLightbox";

const picture = (fill: string, width = 1600, height = 1000) =>
  `data:image/svg+xml,${encodeURIComponent(
    `<svg xmlns="http://www.w3.org/2000/svg" width="${width}" height="${height}"><rect width="100%" height="100%" fill="${fill}"/></svg>`,
  )}`;

const meta = {
  title: "Components/ImageLightbox",
  component: ImageLightbox,
  args: {
    url: picture("#fff"),
    alt: "shot.png",
    steps: { onPrevious: fn(), onNext: fn() },
    onClose: fn(),
  },
} satisfies Meta<typeof ImageLightbox>;

export default meta;
type Story = StoryObj<typeof meta>;

export const ArrowsOnLightImage: Story = {
  play: async ({ canvasElement, args }) => {
    const page = within(canvasElement.ownerDocument.body);
    const arrows = ["Previous image", "Next image"].map((name) =>
      page.getByRole("button", { name }),
    );
    const boxes = () => arrows.map((arrow) => arrow.getBoundingClientRect().toJSON());
    const before = boxes();
    for (const box of before) {
      await expect(box.width).toBeGreaterThanOrEqual(44);
      await expect(box.height).toBeGreaterThanOrEqual(44);
    }

    const image = page.getByRole<HTMLImageElement>("img");
    image.src = picture("#fff", 40, 20);
    await waitFor(() => expect(image.getBoundingClientRect().width).toBe(40));
    await expect(boxes()).toEqual(before);

    await userEvent.click(arrows[1]);
    await expect(args.steps!.onNext).toHaveBeenCalledOnce();
    await expect(args.onClose).not.toHaveBeenCalled();
  },
};

export const ArrowsOnDarkImage: Story = { args: { url: picture("#000") } };

export const FirstImage: Story = {
  args: { steps: { onNext: fn() } },
  play: async ({ canvasElement, args }) => {
    const previous = within(canvasElement.ownerDocument.body).getByRole("button", {
      name: "Previous image",
    });
    await expect(previous).toHaveAttribute("aria-disabled", "true");
    await userEvent.click(previous);
    await expect(args.onClose).not.toHaveBeenCalled();
  },
};

export const FailedToLoad: Story = {
  args: { url: undefined, message: "Couldn't load shot.png." },
};
