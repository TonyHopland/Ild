import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import FormDialog from "./FormDialog";

afterEach(cleanup);

function renderDialog(busy: boolean) {
  const onClose = vi.fn();
  render(
    <>
      <input aria-label="Outside" />
      <FormDialog
        title="New Agent"
        busy={busy}
        submitLabel="Create"
        onSubmit={() => {}}
        onClose={onClose}
      >
        <input aria-label="Name" />
      </FormDialog>
    </>,
  );
  return onClose;
}

const escape = () => fireEvent.keyDown(document.activeElement!, { key: "Escape" });

describe("FormDialog", () => {
  test("nothing closes it while busy", () => {
    const onClose = renderDialog(true);
    const dialog = screen.getByRole("dialog", { name: "New Agent" });

    fireEvent.click(screen.getByRole("button", { name: "Cancel" }));
    fireEvent.click(screen.getByRole("button", { name: "Close" }));
    fireEvent.mouseDown(dialog.parentElement!);
    expect(document.activeElement).toBe(screen.getByLabelText("Name"));
    escape();
    screen.getByLabelText("Name").blur();
    expect(document.activeElement).toBe(document.body);
    escape();

    expect(onClose).not.toHaveBeenCalled();
  });

  test("Escape closes it, but not from somewhere else on the page", () => {
    const onClose = renderDialog(false);

    screen.getByLabelText("Outside").focus();
    escape();
    expect(onClose).not.toHaveBeenCalled();

    screen.getByLabelText("Name").focus();
    escape();
    expect(onClose).toHaveBeenCalledTimes(1);
  });
});
