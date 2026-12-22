import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, waitFor } from "storybook/test";
import "./workitem-v2.css";
import { DescriptionPanel } from "./panels";
import { WorkItemStatus, type WorkItem } from "../../types";

const columns = Array.from({ length: 16 }, (_, i) => `Measurement${i + 1}`);
const image = `data:image/svg+xml,${encodeURIComponent(
  '<svg xmlns="http://www.w3.org/2000/svg" width="3000" height="200"><rect width="3000" height="200" fill="#345"/></svg>',
)}`;

const description = [
  "A description long enough to run the whole width of the column beside the metadata. ".repeat(8),
  "```",
  `const line = "${"a-very-long-line-of-code ".repeat(20)}";`,
  "```",
  `| ${columns.join(" | ")} |`,
  `| ${columns.map(() => "---").join(" | ")} |`,
  `| ${columns.map(() => "unremarkable value").join(" | ")} |`,
  "",
  "![A wide screenshot](wide.svg)",
  "",
  `https://example.com/${"averylongpathsegment".repeat(30)}`,
].join("\n");

const workItem = {
  id: "wi-1",
  title: "A long description",
  description,
  status: WorkItemStatus.Backlog,
} as WorkItem;

const meta: Meta<typeof DescriptionPanel> = {
  title: "WorkItem/DescriptionPanel",
  component: DescriptionPanel,
  args: { workItem },
};

export default meta;
type Story = StoryObj<typeof DescriptionPanel>;

const inOverview = (width: number): Story["render"] =>
  function Overview(args) {
    return (
      <div className="wiv2-overview wiv2-overview-cols" style={{ width }}>
        <div className="wiv2-overview-main">
          <DescriptionPanel {...args} />
        </div>
        <aside className="wiv2-overview-aside">Metadata</aside>
      </div>
    );
  };

const fillsColumnAndContainsItsContent: Story["play"] = async ({ canvasElement }) => {
  const find = (selector: string) => canvasElement.querySelector<HTMLElement>(selector)!;
  const main = find(".wiv2-overview-main");
  const panel = find(".wiv2-description");
  const img = find("img") as HTMLImageElement;
  img.src = image;
  await waitFor(() => expect(img.naturalWidth).toBe(3000));

  const widthOf = (el: Element) => el.getBoundingClientRect().width;
  await expect(Math.abs(widthOf(panel) - widthOf(main))).toBeLessThanOrEqual(1);
  for (const scroller of [find("pre"), find(".markdown-table")]) {
    await expect(scroller.scrollWidth).toBeGreaterThan(scroller.clientWidth);
  }
  for (const el of [main, panel, find(".markdown-body"), find("a").parentElement!]) {
    await expect(el.scrollWidth).toBeLessThanOrEqual(el.clientWidth);
  }
  await expect(widthOf(img)).toBeLessThanOrEqual(widthOf(panel));
};

export const Wide: Story = {
  render: inOverview(1800),
  play: fillsColumnAndContainsItsContent,
};

export const Narrow: Story = {
  render: inOverview(720),
  play: fillsColumnAndContainsItsContent,
};
