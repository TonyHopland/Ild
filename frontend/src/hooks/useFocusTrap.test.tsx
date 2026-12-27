import { afterEach, describe, expect, test } from "vite-plus/test";
import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { useRef, useState } from "react";
import { useFocusTrap } from "./useFocusTrap";

function Harness({
  initialFocus,
  fixedReturn = true,
}: {
  initialFocus?: "first" | "container" | "none";
  fixedReturn?: boolean;
}) {
  const [open, setOpen] = useState(false);
  const opener = useRef<HTMLButtonElement>(null);
  const elsewhere = useRef<HTMLButtonElement>(null);
  const dialog = useRef<HTMLDivElement>(null);
  useFocusTrap(open, dialog, { initialFocus, returnTo: fixedReturn ? opener : undefined });
  return (
    <>
      <button ref={opener} onClick={() => setOpen(true)}>
        Open
      </button>
      <button ref={elsewhere}>Outside</button>
      {open && (
        <div ref={dialog} role="dialog" tabIndex={-1}>
          <button onClick={() => setOpen(false)}>First</button>
          <button>Last</button>
        </div>
      )}
    </>
  );
}

afterEach(cleanup);

const tab = (shiftKey = false) => fireEvent.keyDown(document, { key: "Tab", shiftKey });

describe("useFocusTrap", () => {
  test("moves focus in, keeps Tab and Shift+Tab inside, and returns focus when it closes", () => {
    render(<Harness />);
    const open = screen.getByRole("button", { name: "Open" });
    fireEvent.click(open);
    const first = screen.getByRole("button", { name: "First" });
    const last = screen.getByRole("button", { name: "Last" });
    expect(document.activeElement).toBe(first);

    last.focus();
    tab();
    expect(document.activeElement).toBe(first);
    tab(true);
    expect(document.activeElement).toBe(last);

    // Focus lost to the page (a click on the dialog's backdrop) is pulled back in.
    (document.activeElement as HTMLElement).blur();
    tab();
    expect(document.activeElement).toBe(first);

    fireEvent.click(first);
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(document.activeElement).toBe(open);
  });

  test("can start on the container, and Shift+Tab from it goes to the last control", () => {
    render(<Harness initialFocus="container" />);
    fireEvent.click(screen.getByRole("button", { name: "Open" }));
    const dialog = screen.getByRole("dialog");
    expect(document.activeElement).toBe(dialog);
    tab(true);
    expect(document.activeElement).toBe(screen.getByRole("button", { name: "Last" }));
  });

  test("can leave the first focus to the dialog, and gives focus back to whatever opened it", () => {
    render(<Harness initialFocus="none" fixedReturn={false} />);
    const open = screen.getByRole("button", { name: "Open" });
    open.focus();
    fireEvent.click(open);
    expect(document.activeElement).toBe(open);

    const first = screen.getByRole("button", { name: "First" });
    first.focus();
    fireEvent.click(first);
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(document.activeElement).toBe(open);
  });

  test("leaves a Tab alone while focus is in another dialog stacked above", () => {
    render(<Harness />);
    fireEvent.click(screen.getByRole("button", { name: "Open" }));
    screen.getByRole("button", { name: "Outside" }).focus();
    const event = new KeyboardEvent("keydown", { key: "Tab", bubbles: true, cancelable: true });
    document.activeElement!.dispatchEvent(event);
    expect(event.defaultPrevented).toBe(false);
  });
});
