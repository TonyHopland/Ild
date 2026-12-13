import { useState } from "react";
import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { cleanup, fireEvent, render, screen, within } from "@testing-library/react";
import PermissionsPanel from "./PermissionsPanel";
import type { WorkItemPermissions } from "../../types";
import { DEFAULT_WORK_ITEM_PERMISSIONS } from "../../utils/permissions";

afterEach(cleanup);

const defaults = DEFAULT_WORK_ITEM_PERMISSIONS;

function Hosted({
  initial,
  withDefaults = true,
}: {
  initial: WorkItemPermissions;
  withDefaults?: boolean;
}) {
  const [value, setValue] = useState(initial);
  return (
    <PermissionsPanel
      value={value}
      defaults={withDefaults ? defaults : undefined}
      onChange={setValue}
    />
  );
}

describe("PermissionsPanel", () => {
  test("has one Ask/Allow radio group per permission, in order", () => {
    render(<PermissionsPanel value={defaults} onChange={vi.fn()} />);

    const groups = screen.getAllByRole("radiogroup");
    expect(
      groups.map((g) => document.getElementById(g.getAttribute("aria-labelledby")!)!.textContent),
    ).toEqual(["Open PR", "Merge", "PR comments", "Issue comments", "Edit"]);
    const merge = screen.getByRole("radiogroup", { name: "Merge" });
    expect((within(merge).getByRole("radio", { name: "Ask" }) as HTMLInputElement).checked).toBe(
      true,
    );
    expect((within(merge).getByRole("radio", { name: "Allow" }) as HTMLInputElement).checked).toBe(
      false,
    );
  });

  test("choosing a state reports all five values", () => {
    const onChange = vi.fn();
    render(<PermissionsPanel value={defaults} onChange={onChange} />);

    fireEvent.click(
      within(screen.getByRole("radiogroup", { name: "Merge" })).getByRole("radio", {
        name: "Allow",
      }),
    );

    expect(onChange).toHaveBeenCalledWith({ ...defaults, merge: "allow" });
  });

  test("the line under a permission says what its state means, and follows the state", () => {
    render(<Hosted initial={defaults} />);
    expect(screen.getByText("A person approves the merge.")).toBeTruthy();

    fireEvent.click(
      within(screen.getByRole("radiogroup", { name: "Merge" })).getByRole("radio", {
        name: "Allow",
      }),
    );

    expect(screen.queryByText("A person approves the merge.")).toBeNull();
    expect(screen.getByText("The pull request merges once the merge checks pass.")).toBeTruthy();
  });

  test("marks a value that differs from the default, and Reset puts it back", () => {
    render(<Hosted initial={{ ...defaults, merge: "allow", edit: "allow" }} />);
    expect(screen.getAllByText(/differs from repository default/)).toHaveLength(2);
    expect(
      screen.getAllByText("differs from repository default (Ask)", { selector: "span" }),
    ).toHaveLength(2);

    fireEvent.click(screen.getByRole("button", { name: "Reset Merge to Ask" }));

    const merge = screen.getByRole("radiogroup", { name: "Merge" });
    expect((within(merge).getByRole("radio", { name: "Ask" }) as HTMLInputElement).checked).toBe(
      true,
    );
    expect(screen.getAllByText(/differs from repository default/)).toHaveLength(1);
  });

  test("Reset all restores every value and then goes away", () => {
    render(<Hosted initial={{ ...defaults, merge: "allow", openPr: "ask" }} />);

    fireEvent.click(screen.getByRole("button", { name: "Reset all" }));

    expect(screen.queryByText(/differs from repository default/)).toBeNull();
    expect(screen.queryByRole("button", { name: /Reset/ })).toBeNull();
  });

  test("shows no marker and no Reset when it has no defaults to compare with", () => {
    render(<Hosted initial={{ ...defaults, merge: "allow" }} withDefaults={false} />);

    expect(screen.queryByText(/differs from repository default/)).toBeNull();
    expect(screen.queryByRole("button", { name: /Reset/ })).toBeNull();
  });

  test("disabled turns off every control", () => {
    render(
      <PermissionsPanel
        value={{ ...defaults, merge: "allow" }}
        defaults={defaults}
        onChange={vi.fn()}
        disabled
      />,
    );

    for (const radio of screen.getAllByRole("radio"))
      expect((radio as HTMLInputElement).disabled).toBe(true);
    for (const button of screen.getAllByRole("button"))
      expect((button as HTMLButtonElement).disabled).toBe(true);
  });
});
