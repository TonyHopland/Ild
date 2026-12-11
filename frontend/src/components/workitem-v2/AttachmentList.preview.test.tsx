import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { render, screen, fireEvent, cleanup, act } from "@testing-library/react";
import AttachmentList from "./AttachmentList";
import { WorkItem, WorkItemStatus } from "../../types";
import * as authServices from "../../services/auth";
import * as saveBlobModule from "../../utils/saveBlob";

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

const workItem = {
  id: "wi-1",
  title: "t",
  status: WorkItemStatus.Ready,
  attachments: [
    { id: "a1", fileName: "shot.png", contentType: "image/png", sizeBytes: 10, createdAt: "" },
    { id: "a2", fileName: "doc.pdf", contentType: "application/pdf", sizeBytes: 10, createdAt: "" },
  ],
} as unknown as WorkItem;

function setup(download: () => Promise<Blob>) {
  const downloadSpy = vi
    .spyOn(authServices.workItemService, "downloadAttachment")
    .mockImplementation(download);
  const save = vi.spyOn(saveBlobModule, "saveBlob").mockImplementation(() => {});
  const create = vi.fn(() => "blob:preview");
  const revoke = vi.fn();
  URL.createObjectURL = create;
  URL.revokeObjectURL = revoke;
  const view = render(<AttachmentList workItem={workItem} onRemoved={vi.fn()} />);
  return { downloadSpy, save, create, revoke, view };
}

async function open() {
  await act(async () => {
    fireEvent.click(screen.getByRole("button", { name: "Preview shot.png" }));
    await Promise.resolve();
  });
}

const imageBlob = () => Promise.resolve(new Blob(["x"], { type: "image/png" }));

describe("previewing an image attachment", () => {
  test("only image attachments offer Preview", () => {
    setup(imageBlob);
    expect(screen.getByRole("button", { name: "Preview shot.png" })).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Preview doc.pdf" })).toBeNull();
  });

  test("opens the image in a lightbox without saving it", async () => {
    const { downloadSpy, save } = setup(imageBlob);
    await open();
    expect(downloadSpy).toHaveBeenCalledWith("wi-1", "a1");
    const dialog = screen.getByRole("dialog");
    expect(dialog.querySelector("img")?.getAttribute("src")).toBe("blob:preview");
    expect(save).not.toHaveBeenCalled();
  });

  test.each([
    ["Escape", () => fireEvent.keyDown(document.body, { key: "Escape" })],
    ["the close button", () => fireEvent.click(screen.getByRole("button", { name: "Close" }))],
    ["the backdrop", () => fireEvent.click(screen.getByRole("dialog"))],
  ])("%s closes it and revokes the URL", async (_name, close) => {
    const { revoke } = setup(imageBlob);
    await open();
    await act(async () => {
      close();
    });
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(revoke).toHaveBeenCalledWith("blob:preview");
  });

  test("revokes the URL when the list unmounts while open", async () => {
    const { revoke, view } = setup(imageBlob);
    await open();
    view.unmount();
    expect(revoke).toHaveBeenCalledWith("blob:preview");
  });

  test("a blob that is not an image shows a row error and opens nothing", async () => {
    const { create } = setup(() => Promise.resolve(new Blob(["x"], { type: "text/html" })));
    await open();
    expect(screen.getByText("Can't preview shot.png.")).toBeTruthy();
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(create).not.toHaveBeenCalled();
  });

  test("a preview still loading when the list unmounts is never opened or leaked", async () => {
    let resolve!: (blob: Blob) => void;
    const { create, view } = setup(() => new Promise<Blob>((r) => (resolve = r)));
    await open();
    view.unmount();
    await act(async () => {
      resolve(new Blob(["x"], { type: "image/png" }));
      await Promise.resolve();
    });
    expect(create).not.toHaveBeenCalled();
  });

  test("a failed fetch shows the row error", async () => {
    setup(() => Promise.reject(new Error("boom")));
    await open();
    expect(screen.getByText("boom")).toBeTruthy();
    expect(screen.queryByRole("dialog")).toBeNull();
  });
});
