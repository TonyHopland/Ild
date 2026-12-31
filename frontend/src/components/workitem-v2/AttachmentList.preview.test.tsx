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

function setup(
  download: (workItemId: string, attachmentId: string) => Promise<Blob>,
  item: WorkItem = workItem,
) {
  const downloadSpy = vi
    .spyOn(authServices.workItemService, "downloadAttachment")
    .mockImplementation(download);
  const save = vi.spyOn(saveBlobModule, "saveBlob").mockImplementation(() => {});
  const create = vi.fn<() => string>(() => "blob:preview");
  const revoke = vi.fn();
  URL.createObjectURL = create;
  URL.revokeObjectURL = revoke;
  const view = render(<AttachmentList workItem={item} onRemoved={vi.fn()} />);
  return { downloadSpy, save, create, revoke, view };
}

async function open(fileName = "shot.png") {
  await act(async () => {
    fireEvent.click(screen.getByRole("button", { name: `Preview ${fileName}` }));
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
    expect(screen.queryByRole("button", { name: "Next image" })).toBeNull();
  });

  test("previews an SVG from a data URL, never an object URL", async () => {
    const svg = new Blob(["<svg/>"], { type: "image/svg+xml" });
    // `new Blob` lowercases the type it is given.
    Object.defineProperty(svg, "type", { value: "image/SVG+XML" });
    const { create } = setup(() => Promise.resolve(svg));
    await open();
    const image = await screen.findByAltText("shot.png");
    expect(image.getAttribute("src")).toMatch(/^data:image\/svg\+xml/);
    expect(create).not.toHaveBeenCalled();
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

describe("stepping through the images", () => {
  // The last image is past the fold of the list.
  const gallery = {
    ...workItem,
    attachments: ["1.png", "2.pdf", "3.png", "4.pdf", "5.pdf", "6.png"].map((fileName) => ({
      id: fileName,
      fileName,
      contentType: fileName.endsWith(".png") ? "image/png" : "application/pdf",
      sizeBytes: 10,
      createdAt: "",
    })),
  } as unknown as WorkItem;

  const press = (key: string) =>
    act(async () => {
      fireEvent.keyDown(document.body, { key });
    });
  const click = (name: string) =>
    act(async () => {
      fireEvent.click(screen.getByRole("button", { name }));
    });
  const shown = () => screen.getByRole("dialog").getAttribute("aria-label");

  test("arrows and arrow keys visit every image and stop at the ends", async () => {
    const { downloadSpy, create, revoke } = setup(imageBlob, gallery);
    let made = 0;
    create.mockImplementation(() => `blob:${++made}`);
    await open("1.png");

    await click("Next image");
    expect(shown()).toBe("3.png");
    expect(revoke).toHaveBeenCalledWith("blob:1");

    await press("ArrowRight");
    expect(shown()).toBe("6.png");
    await click("Next image");
    await press("ArrowRight");
    expect(shown()).toBe("6.png");
    expect(downloadSpy).toHaveBeenCalledTimes(3);

    await press("ArrowLeft");
    expect(shown()).toBe("3.png");
    await click("Previous image");
    expect(shown()).toBe("1.png");
  });

  test("the image shown is the last one asked for, whatever order they arrive in", async () => {
    const pending = new Map<string, (blob: Blob) => void>();
    const { create } = setup(
      (_workItemId, id) => new Promise<Blob>((resolve) => pending.set(id, resolve)),
      gallery,
    );
    const arrive = (id: string) =>
      act(async () => {
        pending.get(id)!(new Blob(["x"], { type: "image/png" }));
      });
    await open("1.png");
    await arrive("1.png");

    await press("ArrowRight");
    await press("ArrowRight");
    expect(screen.getByRole("status").textContent).toBe("Loading image…");
    await arrive("6.png");
    await arrive("3.png");

    expect(shown()).toBe("6.png");
    expect(screen.getByRole("dialog").querySelector("img")?.getAttribute("alt")).toBe("6.png");
    expect(create).toHaveBeenCalledTimes(2);
  });

  test("an image that cannot be loaded says so and can be stepped past", async () => {
    setup(
      (_workItemId, id) => (id === "3.png" ? Promise.reject(new Error()) : imageBlob()),
      gallery,
    );
    await open("1.png");

    await press("ArrowRight");
    expect(screen.getByRole("status").textContent).toBe("Couldn't load 3.png.");

    await press("ArrowRight");
    const image = () => screen.getByRole("dialog").querySelector("img")!;
    expect(image().getAttribute("alt")).toBe("6.png");

    // Downloaded, but the browser cannot decode it.
    const undecodable = image();
    fireEvent.error(undecodable);
    expect(screen.getByRole("status").textContent).toBe("Couldn't load 6.png.");

    await press("ArrowLeft");
    await press("ArrowLeft");
    fireEvent.error(undecodable);
    expect(image().getAttribute("alt")).toBe("1.png");
  });
});
