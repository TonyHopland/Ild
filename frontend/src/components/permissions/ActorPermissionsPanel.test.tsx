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
    expect(screen.getByText("Creates work items.")).toBeTruthy();
    expect(
      screen.getByText("Each start, queue, reorder, pause, resume or stop is a request."),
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

  test("Drive work allows acting, creating, controlling and answering and asks for variables and templates", () => {
    expect(drivesWork.label).toBe("Drive work");
    expect(drivesWork.permissions).toEqual({
      actOnWorkItems: "allow",
      createWorkItems: "allow",
      controlRuns: "allow",
      answerRuns: "allow",
      changeGlobalVariables: "ask",
      changeLoopTemplates: "ask",
      scope: "own",
    });
  });
});

describe("PermissionsBadge", () => {
  test.each([
    [CHAT_PERMISSIONS, "Acts on own · asks to control"],
    [
      { ...CHAT_PERMISSIONS, controlRuns: "allow", scope: "selected" },
      "Acts on own and selected · controls",
    ],
    [{ ...CHAT_PERMISSIONS, controlRuns: "allow", scope: "all" }, "Acts on all · controls"],
    [{ ...CHAT_PERMISSIONS, actOnWorkItems: "ask" }, "Asks to act on own · asks to control"],
    [SCHEDULE_PERMISSIONS, "Acts on own"],
    [{ ...CHAT_PERMISSIONS, actOnWorkItems: "off", controlRuns: "allow" }, "Controls"],
    [{ ...GRANT_PERMISSIONS, createWorkItems: "allow" }, "Does not act"],
    [GRANT_PERMISSIONS, "Read only"],
  ] as [ActorPermissions, string][])("%j reads %s", (permissions, text) => {
    expect(actorSummary(permissions)).toBe(text);
    render(<PermissionsBadge permissions={permissions} />);
    expect(screen.getByText(text)).toBeTruthy();
    cleanup();
  });

  test("the title lists every permission and the scope", () => {
    render(<PermissionsBadge permissions={{ ...CHAT_PERMISSIONS, scope: "all" }} />);
    const title = screen.getByText(/^Acts on all/).getAttribute("title")!;
    for (const permission of ACTOR_PERMISSIONS) expect(title).toContain(`${permission.label}: `);
    expect(title).toContain("Scope: All");
  });

  test("a chat without permissions shows no badge", () => {
    const { container } = render(<PermissionsBadge permissions={undefined} />);
    expect(container.firstChild).toBeNull();
  });
});
