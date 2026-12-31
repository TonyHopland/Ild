import { afterEach, beforeEach, describe, expect, test, vi } from "vite-plus/test";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import MarkdownRenderer from "./MarkdownRenderer";
import * as authServices from "../services/auth";

const WORK_ITEM = "wi-1";
const ATTACHMENT = "9c6f4a2e-1111-2222-3333-444455556666";
const REFERENCE = `![the fix](/api/v1/workitems/${WORK_ITEM}/attachments/${ATTACHMENT})`;

let createObjectURL: ReturnType<typeof vi.fn>;
let revokeObjectURL: ReturnType<typeof vi.fn>;

beforeEach(() => {
  createObjectURL = vi.fn(() => "blob:shot");
  revokeObjectURL = vi.fn();
  vi.stubGlobal("URL", Object.assign(URL, { createObjectURL, revokeObjectURL }));
});

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

describe("MarkdownRenderer attachment images", () => {
  test("a reference to a work item attachment is fetched through the API client and shown from an object URL", async () => {
    const download = vi
      .spyOn(authServices.workItemService, "downloadAttachment")
      .mockResolvedValue(new Blob(["png"], { type: "image/png" }));

    render(<MarkdownRenderer content={REFERENCE} />);

    expect(screen.getByRole("status").textContent).toContain("Loading");
    const image = (await screen.findByAltText("the fix")) as HTMLImageElement;
    expect(image.getAttribute("src")).toBe("blob:shot");
    expect(download).toHaveBeenCalledWith(WORK_ITEM, ATTACHMENT);
  });

  test("an SVG is shown from a data URL, never an object URL", async () => {
    vi.spyOn(authServices.workItemService, "downloadAttachment").mockResolvedValue(
      new Blob(["<svg/>"], { type: "image/svg+xml; charset=utf-8" }),
    );

    render(<MarkdownRenderer content={REFERENCE} />);

    const image = await screen.findByAltText("the fix");
    expect(image.getAttribute("src")).toMatch(/^data:image\/svg\+xml/);
    expect(createObjectURL).not.toHaveBeenCalled();
  });

  test("a failed fetch shows that the attachment is gone", async () => {
    vi.spyOn(authServices.workItemService, "downloadAttachment").mockRejectedValue({
      status: 404,
      message: "Not Found",
    });

    render(<MarkdownRenderer content={REFERENCE} />);

    expect(await screen.findByText(/Attachment no longer available/)).toBeTruthy();
    expect(document.querySelector("img")).toBeNull();
  });

  test("a failure other than the attachment being gone is not reported as gone", async () => {
    vi.spyOn(authServices.workItemService, "downloadAttachment").mockRejectedValue({
      status: 500,
      message: "boom",
    });

    render(<MarkdownRenderer content={REFERENCE} />);

    expect(await screen.findByText(/Couldn't load image/)).toBeTruthy();
    expect(screen.queryByText(/no longer available/)).toBeNull();
  });

  test("a file that is not an image is never opened", async () => {
    vi.spyOn(authServices.workItemService, "downloadAttachment").mockResolvedValue(
      new Blob(["<html></html>"], { type: "text/html" }),
    );

    render(<MarkdownRenderer content={REFERENCE} />);

    expect(await screen.findByText(/Attachment no longer available/)).toBeTruthy();
    expect(createObjectURL).not.toHaveBeenCalled();
  });

  test("an ordinary image URL renders as before and is not fetched through the client", () => {
    const download = vi.spyOn(authServices.workItemService, "downloadAttachment");

    render(<MarkdownRenderer content="![logo](https://example.com/logo.png)" />);

    expect(screen.getByAltText("logo").getAttribute("src")).toBe("https://example.com/logo.png");
    expect(download).not.toHaveBeenCalled();
  });

  test("the object URL is revoked when the image unmounts", async () => {
    vi.spyOn(authServices.workItemService, "downloadAttachment").mockResolvedValue(
      new Blob(["png"], { type: "image/png" }),
    );

    const { unmount } = render(<MarkdownRenderer content={REFERENCE} />);
    await screen.findByAltText("the fix");
    expect(revokeObjectURL).not.toHaveBeenCalled();

    unmount();

    expect(revokeObjectURL).toHaveBeenCalledWith("blob:shot");
  });

  test("a fetch that finishes after unmount creates no object URL", async () => {
    let resolve!: (blob: Blob) => void;
    vi.spyOn(authServices.workItemService, "downloadAttachment").mockReturnValue(
      new Promise<Blob>((r) => (resolve = r)),
    );

    const { unmount } = render(<MarkdownRenderer content={REFERENCE} />);
    unmount();
    resolve(new Blob(["png"], { type: "image/png" }));
    await Promise.resolve();

    expect(createObjectURL).not.toHaveBeenCalled();
  });

  test("clicking the image shows it at full size until it is dismissed", async () => {
    vi.spyOn(authServices.workItemService, "downloadAttachment").mockResolvedValue(
      new Blob(["png"], { type: "image/png" }),
    );
    render(<MarkdownRenderer content={REFERENCE} />);

    fireEvent.click(await screen.findByRole("button", { name: /View the fix full size/ }));

    const dialog = await screen.findByRole("dialog");
    expect(dialog.querySelector("img")?.getAttribute("src")).toBe("blob:shot");
    fireEvent.keyDown(document.body, { key: "Escape" });
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
  });
});
