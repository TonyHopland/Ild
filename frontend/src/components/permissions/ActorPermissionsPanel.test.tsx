import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { cleanup, fireEvent, render, screen, within } from "@testing-library/react";
import ActorPermissionsPanel from "./ActorPermissionsPanel";
import PermissionsBadge from "./PermissionsBadge";
import type { ActorPermissions } from "../../types";
import {
  ACTOR_PERMISSIONS,
  CHAT_PERMISSIONS,
  GRANT_PERMISSIONS,
  GRANT_PRESETS,
  SCHEDULE_PERMISSIONS,
  actorSummary,
} from "../../utils/actorPermissions";

afterEach(cleanup);

const group = (name: string) => screen.getByRole("radiogroup", { name });

describe("ActorPermissionsPanel", () => {
  test("every permission can be set to Off, Ask and Allow, keeping the others", () => {
    for (const permission of ACTOR_PERMISSIONS) {
      for (const state of ["off", "ask", "allow"] as const) {
        const onChange = vi.fn();
        render(<ActorPermissionsPanel value={CHAT_PERMISSIONS} onChange={onChange} />);
        const label = state === "off" ? "Off" : state === "ask" ? "Ask" : "Allow";
        const input = within(group(permission.label)).getByLabelText(label) as HTMLInputElement;
        expect(input.checked).toBe(CHAT_PERMISSIONS[permission.key] === state);
        if (!input.checked) {
          fireEvent.click(input);
          expect(onChange).toHaveBeenCalledWith({ ...CHAT_PERMISSIONS, [permission.key]: state });
        }
        cleanup();
      }
    }
  });

  test("each permission says in one line what its chosen state means", () => {
    render(<ActorPermissionsPanel value={GRANT_PERMISSIONS} onChange={vi.fn()} />);
    expect(screen.getByText("Cannot create work items.")).toBeTruthy();
    cleanup();
    render(<ActorPermissionsPanel value={CHAT_PERMISSIONS} onChange={vi.fn()} />);
    expect(screen.getByText("Creates new work items in the Backlog.")).toBeTruthy();
    expect(
      screen.getByText(
        "Asks a person before it queues, starts, reorders, pauses, resumes, stops or answers a run, merges or comments. It pulls the branch and uses the preview inside its scope without asking.",
      ),
    ).toBeTruthy();
  });

  test("the scope can be set to each of its three values", () => {
    for (const scope of ["own", "selected", "all"] as const) {
      const onChange = vi.fn();
      const other: ActorPermissions = {
        ...CHAT_PERMISSIONS,
        scope: scope === "own" ? "all" : "own",
      };
      render(<ActorPermissionsPanel value={other} onChange={onChange} />);
      fireEvent.click(
        within(group("Scope")).getByLabelText(scope[0].toUpperCase() + scope.slice(1)),
      );
      expect(onChange).toHaveBeenCalledWith({ ...other, scope });
      cleanup();
    }
  });

  test("the item picker appears only for the Selected scope, with the list and its removal", () => {
    const onRemoveItem = vi.fn();
    const props = {
      onChange: vi.fn(),
      items: [{ workItemId: "WI-1", title: "Fix login", status: "Ready", gone: false }],
      onAddItem: vi.fn(),
      onRemoveItem,
    };
    const { rerender } = render(<ActorPermissionsPanel value={CHAT_PERMISSIONS} {...props} />);
    expect(screen.queryByLabelText("Search work items to add")).toBeNull();
    expect(screen.queryByText("Fix login")).toBeNull();

    rerender(
      <ActorPermissionsPanel value={{ ...CHAT_PERMISSIONS, scope: "selected" }} {...props} />,
    );
    expect(screen.getByLabelText("Search work items to add")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Remove WI-1 from the list" }));
    expect(onRemoveItem).toHaveBeenCalledWith("WI-1");

    rerender(<ActorPermissionsPanel value={{ ...CHAT_PERMISSIONS, scope: "all" }} {...props} />);
    expect(screen.queryByLabelText("Search work items to add")).toBeNull();
  });

  test("without a list of its own, Selected shows the note instead of a picker", () => {
    render(
      <ActorPermissionsPanel
        value={{ ...SCHEDULE_PERMISSIONS, scope: "selected" }}
        onChange={vi.fn()}
        selectedNote="Each chat starts with an empty list."
      />,
    );
    expect(screen.getByText("Each chat starts with an empty list.")).toBeTruthy();
    expect(screen.queryByLabelText("Search work items to add")).toBeNull();
  });

  test("disabled turns every choice off", () => {
    render(<ActorPermissionsPanel value={CHAT_PERMISSIONS} onChange={vi.fn()} disabled />);
    for (const radio of screen.getAllByRole("radio"))
      expect((radio as HTMLInputElement).disabled).toBe(true);
  });
});

describe("the grant presets", () => {
  const [readOnly, drivesWork] = GRANT_PRESETS;

  test("Read only turns everything off and keeps the scope own", () => {
    expect(readOnly.label).toBe("Read only");
    expect(readOnly.permissions).toEqual(GRANT_PERMISSIONS);
  });

  test("Drive work allows creating, editing and managing runs", () => {
    expect(drivesWork.label).toBe("Drive work");
    expect(drivesWork.permissions).toEqual({
      createWorkItems: "allow",
      editWorkItems: "allow",
      manageRuns: "allow",
      scope: "own",
    });
  });
});

describe("the override of work item permissions", () => {
  const toggle = () => screen.getByRole("checkbox", { name: "Override work item permissions" });

  test("is not offered unless the holder takes it, as for a grant or a schedule", () => {
    render(<ActorPermissionsPanel value={GRANT_PERMISSIONS} onChange={vi.fn()} />);
    expect(screen.queryByRole("checkbox", { name: "Override work item permissions" })).toBeNull();
  });

  test("shows off with a warning, and a click asks for it on", () => {
    const onOverrideChange = vi.fn();
    render(
      <ActorPermissionsPanel
        value={CHAT_PERMISSIONS}
        onChange={vi.fn()}
        onOverrideChange={onOverrideChange}
      />,
    );
    expect((toggle() as HTMLInputElement).checked).toBe(false);
    expect(screen.getByText(/lets the chat merge and comment without asking/)).toBeTruthy();
    fireEvent.click(toggle());
    expect(onOverrideChange).toHaveBeenCalledWith(true);
  });

  test("shows on and turns off, but a click is ignored while a save is in flight", () => {
    const onOverrideChange = vi.fn();
    const { rerender } = render(
      <ActorPermissionsPanel
        value={CHAT_PERMISSIONS}
        onChange={vi.fn()}
        overrideItemPermissions
        onOverrideChange={onOverrideChange}
      />,
    );
    expect((toggle() as HTMLInputElement).checked).toBe(true);
    fireEvent.click(toggle());
    expect(onOverrideChange).toHaveBeenCalledWith(false);
    onOverrideChange.mockClear();
    rerender(
      <ActorPermissionsPanel
        value={CHAT_PERMISSIONS}
        onChange={vi.fn()}
        overrideItemPermissions
        onOverrideChange={onOverrideChange}
        busy
      />,
    );
    fireEvent.click(toggle());
    expect(onOverrideChange).not.toHaveBeenCalled();
  });
});

describe("PermissionsBadge", () => {
  test.each([
    [CHAT_PERMISSIONS, "Edits own · asks to manage runs"],
    [
      { ...CHAT_PERMISSIONS, manageRuns: "allow", scope: "selected" },
      "Edits own and selected · manages runs",
    ],
    [{ ...CHAT_PERMISSIONS, manageRuns: "allow", scope: "all" }, "Edits all · manages runs"],
    [{ ...CHAT_PERMISSIONS, editWorkItems: "ask" }, "Asks to edit own · asks to manage runs"],
    [{ ...CHAT_PERMISSIONS, manageRuns: "off" }, "Edits own"],
    [{ ...CHAT_PERMISSIONS, editWorkItems: "off", manageRuns: "allow" }, "Manages runs"],
    [{ ...GRANT_PERMISSIONS, createWorkItems: "allow" }, "Creates work items"],
    [GRANT_PERMISSIONS, "Reads · asks for settings changes"],
  ] as [ActorPermissions, string][])("%j reads %s", (permissions, text) => {
    expect(actorSummary(permissions)).toBe(text);
    render(<PermissionsBadge permissions={permissions} />);
    expect(screen.getByText(text)).toBeTruthy();
    cleanup();
  });

  test("the title lists every permission and the scope", () => {
    render(<PermissionsBadge permissions={{ ...CHAT_PERMISSIONS, scope: "all" }} />);
    const title = screen.getByText(/^Edits all/).getAttribute("title")!;
    for (const permission of ACTOR_PERMISSIONS) expect(title).toContain(`${permission.label}: `);
    expect(title).toContain("Scope: All");
  });

  test("a chat without permissions shows no badge", () => {
    const { container } = render(<PermissionsBadge permissions={undefined} />);
    expect(container.firstChild).toBeNull();
  });
});

describe("the fixed lines", () => {
  test("the panel says what no switch changes", () => {
    render(<ActorPermissionsPanel value={CHAT_PERMISSIONS} onChange={vi.fn()} />);
    expect(screen.getByText("Outside its scope it can only ask.")).toBeTruthy();
    expect(screen.getByText("Changing variables and loop templates always asks you.")).toBeTruthy();
  });
});

describe("the texts read alone", () => {
  test("no manage runs text points at a list the panel does not show, and the scope reads as one sentence", () => {
    for (const info of ACTOR_PERMISSIONS) {
      for (const text of Object.values(info.means)) expect(text).not.toMatch(/\b(these|those)\b/i);
    }
    for (const scope of ["own", "selected", "all"] as const) {
      render(<ActorPermissionsPanel value={{ ...CHAT_PERMISSIONS, scope }} onChange={vi.fn()} />);
      expect(screen.queryByText(/Which work items/)).toBeNull();
      expect(screen.getByText(/^Reaches /)).toBeTruthy();
      cleanup();
    }
  });
});
