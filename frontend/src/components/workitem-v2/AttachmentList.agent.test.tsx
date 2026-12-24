import { afterEach, describe, expect, test } from "vite-plus/test";
import { cleanup, fireEvent, render, screen, within } from "@testing-library/react";
import AttachmentList from "./AttachmentList";
import { WorkItem, WorkItemStatus } from "../../types";

afterEach(cleanup);

const attachment = (id: string, fileName: string) => ({
  id,
  fileName,
  contentType: "image/png",
  sizeBytes: 10,
});

describe("AttachmentList", () => {
  test("marks the attachments an agent uploaded and leaves a person's unmarked, all removable", () => {
    const workItem = {
      id: "wi-1",
      title: "t",
      status: WorkItemStatus.Ready,
      attachments: [attachment("a", "mine.png"), attachment("b", "agent-shot.png")],
      agentUploadedAttachmentIds: ["b"],
    } as unknown as WorkItem;

    render(<AttachmentList workItem={workItem} onRemoved={() => {}} />);

    const [mine, agents] = screen.getAllByRole("listitem");
    expect(within(mine).queryByText("agent")).toBeNull();
    expect(within(agents).getByText("agent")).toBeTruthy();
    expect(
      within(agents).getByRole("button", { name: /Remove attachment agent-shot.png/ }),
    ).toBeTruthy();
    expect(within(agents).getByRole("button", { name: /Download agent-shot.png/ })).toBeTruthy();
  });

  test("folds a long list behind Show all, with each full name on hover", () => {
    const workItem = {
      id: "wi-1",
      attachments: [1, 2, 3, 4, 5, 6].map((n) => attachment(`${n}`, `shot-${n}.png`)),
    } as unknown as WorkItem;

    render(<AttachmentList workItem={workItem} onRemoved={() => {}} />);

    expect(screen.getAllByRole("listitem")).toHaveLength(5);
    expect(screen.getByText("shot-1.png").getAttribute("title")).toBe("shot-1.png");
    fireEvent.click(screen.getByRole("button", { name: "Show all 6" }));
    expect(screen.getAllByRole("listitem")).toHaveLength(6);
  });
});
