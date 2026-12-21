import { afterEach, describe, expect, test } from "vite-plus/test";
import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { useRef, useState } from "react";
import { useFocusTrap } from "./useFocusTrap";

function Harness() {
  const [open, setOpen] = useState(false);
  const opener = useRef<HTMLButtonElement>(null);
  const dialog = useRef<HTMLDivElement>(null);
  useFocusTrap(open, dialog, opener);
  return (
    <>
      <button ref={opener} onClick={() => setOpen(true)}>
        Open
      </button>
      <button>Outside</button>
      {open && (
        <div ref={dialog} role="dialog">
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

    screen.getByRole("button", { name: "Outside" }).focus();
    tab();
    expect(document.activeElement).toBe(first);

    fireEvent.click(first);
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(document.activeElement).toBe(open);
  });
});
