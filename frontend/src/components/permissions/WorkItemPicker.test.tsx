import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { fireEvent, render, screen } from "@testing-library/react";
import { workItemService } from "../../services/auth";
import { WorkItemStatus, type WorkItem } from "../../types";
import { WorkItemPicker } from "./WorkItemPicker";

afterEach(() => {
  vi.restoreAllMocks();
});

const items = ["WI-1", "WI-2", "WI-3"].map(
  (id) => ({ id, title: `Item ${id}`, status: WorkItemStatus.Ready }) as WorkItem,
);

/** The search finds the items whose id starts with the text. */
function renderPicker() {
  vi.spyOn(workItemService, "getPage").mockImplementation(async ({ search }) => {
    const found = items.filter((w) => w.id.startsWith(search!));
    return { items: found, total: found.length };
  });
  const onPick = vi.fn();
  const onSubmit = vi.fn((e: { preventDefault: () => void }) => e.preventDefault());
  const onOuterKey = vi.fn();
  render(
    <div onKeyDown={onOuterKey}>
      <form onSubmit={onSubmit}>
        <WorkItemPicker exclude={new Set()} onPick={onPick} />
      </form>
    </div>,
  );
  const box = screen.getByRole<HTMLInputElement>("combobox");
  box.focus();
  const type = (value: string) => fireEvent.change(box, { target: { value } });
  /** Returns false when the key's default action was prevented. */
  const press = (key: string, init: object = {}) => fireEvent.keyDown(box, { key, ...init });
  return { box, type, press, onPick, onSubmit, onOuterKey };
}

const highlighted = () => screen.getByRole("option", { selected: true }).textContent;
const results = () => screen.findByRole("listbox", { name: "Matching work items" });

describe("WorkItemPicker", () => {
  test("highlights the first result, moves with the arrows and picks with Enter", async () => {
    const { box, type, press, onPick } = renderPicker();
    expect(box.getAttribute("aria-expanded")).toBe("false");

    type("WI");
    const list = await results();
    expect(box.getAttribute("aria-expanded")).toBe("true");
    expect(box.getAttribute("aria-controls")).toBe(list.id);
    expect(highlighted()).toContain("WI-1");

    press("ArrowUp");
    expect(highlighted()).toContain("WI-3");
    press("ArrowDown");
    press("ArrowDown");
    expect(highlighted()).toContain("WI-2");
    expect(box.getAttribute("aria-activedescendant")).toBe(
      screen.getByRole("option", { selected: true }).id,
    );

    press("Enter");
    expect(onPick).toHaveBeenCalledExactlyOnceWith(items[1]);
    expect(box.value).toBe("");
    expect(document.activeElement).toBe(box);
  });

  test("Enter before the results have arrived picks nothing and does not submit the form", async () => {
    const { type, press, onPick, onSubmit } = renderPicker();

    type("WI-1");
    expect(press("Enter")).toBe(false);
    await results();

    type("WI-2");
    expect(press("Enter")).toBe(false);
    expect(screen.queryByRole("listbox")).toBeNull();
    expect(onPick).not.toHaveBeenCalled();
    expect(onSubmit).not.toHaveBeenCalled();

    await results();
    expect(onPick).not.toHaveBeenCalled();
    press("Enter");
    expect(onPick).toHaveBeenCalledExactlyOnceWith(items[1]);
  });

  test("keys of a composing input method are left to it", async () => {
    const { type, press, onPick } = renderPicker();
    type("WI");
    await results();

    expect(press("Enter", { isComposing: true })).toBe(true);
    expect(press("Enter", { keyCode: 229 })).toBe(true);
    expect(onPick).not.toHaveBeenCalled();
  });

  test("Escape closes the results alone, and Down or typing reopens them", async () => {
    const { box, type, press, onPick, onOuterKey } = renderPicker();
    type("WI");
    await results();

    expect(press("Escape")).toBe(false);
    expect(screen.queryByRole("listbox")).toBeNull();
    expect(box.getAttribute("aria-expanded")).toBe("false");
    expect(box.value).toBe("WI");
    expect(onOuterKey).not.toHaveBeenCalled();
    press("Enter");
    expect(onPick).not.toHaveBeenCalled();

    press("ArrowDown");
    expect(highlighted()).toContain("WI-1");

    press("Escape");
    type("WI-");
    await results();
  });

  test("Escape with no results, and Tab, are left alone", async () => {
    const { type, press, onPick, onOuterKey } = renderPicker();

    expect(press("Escape")).toBe(true);
    expect(onOuterKey).toHaveBeenCalledTimes(1);
    type("WI");
    await results();
    expect(press("Tab")).toBe(true);
    expect(onPick).not.toHaveBeenCalled();
  });

  test("a mouse pick empties the box and leaves it focused", async () => {
    const { box, type, onPick } = renderPicker();
    type("WI");
    await results();
    const option = screen.getByRole("option", { name: /WI-3/ });

    // Prevented, so the press does not move the focus to the result.
    expect(fireEvent.mouseDown(option)).toBe(false);
    box.blur();
    fireEvent.click(option);

    expect(onPick).toHaveBeenCalledExactlyOnceWith(items[2]);
    expect(box.value).toBe("");
    expect(document.activeElement).toBe(box);
  });
});
