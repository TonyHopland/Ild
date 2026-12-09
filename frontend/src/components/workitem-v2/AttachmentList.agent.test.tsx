import { afterEach, describe, expect, test } from "vite-plus/test";
import { cleanup, render, screen, within } from "@testing-library/react";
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
});
