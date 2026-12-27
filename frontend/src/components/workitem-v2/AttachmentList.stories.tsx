import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, within } from "storybook/test";
import { workItem } from "../../test-fixtures/runs";
import AttachmentList from "./AttachmentList";
import "./workitem-v2.css";

const file = (id: string, fileName: string, contentType: string) => ({
  id,
  fileName,
  contentType,
  sizeBytes: 12_345,
  createdAt: "2026-06-01T10:00:00Z",
});

const long = "screenshot-of-the-export-dialog-with-every-option-expanded-".repeat(2);

const meta = {
  title: "WorkItem/AttachmentList",
  component: AttachmentList,
  args: {
    workItem: workItem({
      attachments: [
        file("a", "chart.png", "image/png"),
        file("b", `${long}.png`, "image/png"),
        file("c", `${long}.log`, "text/plain"),
      ],
      agentUploadedAttachmentIds: ["b"],
    }),
    onRemoved: () => {},
  },
} satisfies Meta<typeof AttachmentList>;

export default meta;
type Story = StoryObj<typeof meta>;

export const LongNamesNarrow: Story = {
  render: (args) => (
    <div style={{ width: 280 }}>
      <AttachmentList {...args} />
    </div>
  ),
  play: async ({ canvasElement }) => {
    for (const row of within(canvasElement).getAllByRole("listitem")) {
      const tops = within(row)
        .getAllByRole("button")
        .map((button) => button.getBoundingClientRect().top);
      await expect(new Set(tops).size).toBe(1);
      await expect(row.scrollWidth).toBeLessThanOrEqual(row.clientWidth);
    }
    const name = within(canvasElement).getByText(`${long}.png`);
    const lineHeight = parseFloat(getComputedStyle(name).fontSize) * 2;
    await expect(name.getBoundingClientRect().height).toBeLessThan(lineHeight);
    await expect(name.scrollWidth).toBeGreaterThan(name.clientWidth);
  },
};
