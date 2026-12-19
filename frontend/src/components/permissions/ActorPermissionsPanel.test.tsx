import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { cleanup, fireEvent, render, screen, within } from "@testing-library/react";
import ActorPermissionsPanel from "./ActorPermissionsPanel";
import ChatStatusIcons from "../ChatStatusIcons";
import type { ActorPermissions } from "../../types";
import {
  chatReach,
  chatRuns,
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

describe("the Repositories permission", () => {
  test("is shown only where a handler is given, Off unless on, and sends Off or Allow", () => {
    const { unmount } = render(
      <ActorPermissionsPanel value={CHAT_PERMISSIONS} onChange={vi.fn()} />,
    );
    expect(screen.queryByRole("radiogroup", { name: "Repositories" })).toBeNull();
    unmount();

    const onRepositoriesChange = vi.fn();
    render(
      <ActorPermissionsPanel
        value={CHAT_PERMISSIONS}
        onChange={vi.fn()}
        onRepositoriesChange={onRepositoriesChange}
      />,
    );
    const repositories = screen.getByRole("radiogroup", { name: "Repositories" });
    expect((within(repositories).getByLabelText("Off") as HTMLInputElement).checked).toBe(true);
    expect(screen.getByText("Cannot clone repositories.")).toBeTruthy();
    fireEvent.click(within(repositories).getByLabelText("Allow"));
    expect(onRepositoriesChange).toHaveBeenCalledWith(true);
  });
});

describe("the override of work item permissions", () => {
  const overrideGroup = () => group("Override work item permissions");

  test("is not offered unless the holder takes it, as for a grant or a schedule", () => {
    render(<ActorPermissionsPanel value={GRANT_PERMISSIONS} onChange={vi.fn()} />);
    expect(screen.queryByRole("radiogroup", { name: "Override work item permissions" })).toBeNull();
    cleanup();
    render(<ActorPermissionsPanel value={SCHEDULE_PERMISSIONS} onChange={vi.fn()} />);
    expect(screen.queryByRole("radiogroup", { name: "Override work item permissions" })).toBeNull();
  });

  test("is a switch with Off and Allow only, Off chosen, and Allow asks for it on", () => {
    const onOverrideChange = vi.fn();
    render(
      <ActorPermissionsPanel
        value={{ ...CHAT_PERMISSIONS, manageRuns: "allow" }}
        onChange={vi.fn()}
        onOverrideChange={onOverrideChange}
      />,
    );
    const radios = within(overrideGroup()).getAllByRole("radio") as HTMLInputElement[];
    expect(radios.map((r) => r.parentElement!.textContent)).toEqual(["Off", "Allow"]);
    expect(radios.map((r) => r.checked)).toEqual([true, false]);
    expect(screen.getByText(/makes a merge or comment a request/)).toBeTruthy();
    fireEvent.click(within(overrideGroup()).getByLabelText("Allow"));
    expect(onOverrideChange).toHaveBeenCalledWith(true);
  });

  test("only Allow on this row is red, and only when chosen, also while Manage runs is Off or Ask", () => {
    const { rerender } = render(
      <ActorPermissionsPanel
        value={CHAT_PERMISSIONS}
        onChange={vi.fn()}
        onOverrideChange={vi.fn()}
      />,
    );
    const dangerous = () => document.querySelectorAll(".permissions-option.is-danger");
    expect(dangerous()).toHaveLength(1);
    expect(dangerous()[0].classList.contains("is-selected")).toBe(false);
    for (const manageRuns of ["off", "ask", "allow"] as const) {
      rerender(
        <ActorPermissionsPanel
          value={{ ...CHAT_PERMISSIONS, manageRuns }}
          onChange={vi.fn()}
          overrideItemPermissions
          onOverrideChange={vi.fn()}
        />,
      );
      const red = document.querySelectorAll(".permissions-option.is-danger.is-selected");
      expect(red).toHaveLength(1);
      expect(red[0].textContent).toBe("Allow");
      expect(
        within(group("Manage runs")).getByLabelText("Allow").parentElement!.className,
      ).not.toContain("is-danger");
    }
  });

  test("shows Allow and turns Off, but a click is ignored while a save is in flight", () => {
    const onOverrideChange = vi.fn();
    const { rerender } = render(
      <ActorPermissionsPanel
        value={CHAT_PERMISSIONS}
        onChange={vi.fn()}
        overrideItemPermissions
        onOverrideChange={onOverrideChange}
      />,
    );
    expect((within(overrideGroup()).getByLabelText("Allow") as HTMLInputElement).checked).toBe(
      true,
    );
    fireEvent.click(within(overrideGroup()).getByLabelText("Off"));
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
    fireEvent.click(within(overrideGroup()).getByLabelText("Off"));
    expect(onOverrideChange).not.toHaveBeenCalled();
  });

  test("the texts follow it: Manage runs on Allow says it merges and comments, and with Manage runs on Ask it has no effect", () => {
    const { rerender } = render(
      <ActorPermissionsPanel
        value={{ ...CHAT_PERMISSIONS, manageRuns: "allow" }}
        onChange={vi.fn()}
        onOverrideChange={vi.fn()}
      />,
    );
    expect(screen.getByText(/Manages runs as each work item's own permissions say/)).toBeTruthy();
    rerender(
      <ActorPermissionsPanel
        value={{ ...CHAT_PERMISSIONS, manageRuns: "allow" }}
        onChange={vi.fn()}
        overrideItemPermissions
        onOverrideChange={vi.fn()}
      />,
    );
    expect(screen.queryByText(/as each work item's own permissions say/)).toBeNull();
    expect(screen.getByText(/Manages runs; merges and comments at once/)).toBeTruthy();
    rerender(
      <ActorPermissionsPanel
        value={CHAT_PERMISSIONS}
        onChange={vi.fn()}
        overrideItemPermissions
        onOverrideChange={vi.fn()}
      />,
    );
    expect(screen.getByText("No effect unless Manage runs is Allow.")).toBeTruthy();
    // The choice is kept while Manage runs is Ask.
    expect((within(overrideGroup()).getByLabelText("Allow") as HTMLInputElement).checked).toBe(
      true,
    );
  });

  test.each(["own", "selected"] as const)(
    "sits under Manage runs, and Scope's texts and list stay together with Scope on %s",
    (scope) => {
      const { container } = render(
        <ActorPermissionsPanel
          value={{ ...CHAT_PERMISSIONS, scope }}
          onChange={vi.fn()}
          onOverrideChange={vi.fn()}
          onAddItem={vi.fn()}
          onRemoveItem={vi.fn()}
        />,
      );
      const text = (container.textContent ?? "").replace(/\s+/g, " ");
      const at = (needle: string) => {
        const i = text.indexOf(needle);
        expect(i).toBeGreaterThanOrEqual(0);
        return i;
      };
      const manage = at("Manage runs");
      const override = at("Override work item permissions");
      const scopeAt = text.indexOf("Scope", override);
      const outside = at("Outside its scope it can only ask.");
      const closing = at("Changing variables and loop templates always asks you.");
      expect(manage).toBeLessThan(override);
      expect(override).toBeLessThan(scopeAt);
      expect(scopeAt).toBeLessThan(outside);
      expect(outside).toBeLessThan(closing);
      if (scope === "selected") {
        const list = at("Selected work items");
        expect(outside).toBeLessThan(list);
        expect(list).toBeLessThan(closing);
        // Only Scope's own texts stand between Scope and its list.
        expect(text.slice(scopeAt, list)).not.toContain("Override");
        expect(text.slice(scopeAt, list)).not.toContain("Changing variables");
      }
      // The override row is the one right after Manage runs' own row.
      const rows = Array.from(container.querySelectorAll("li.permissions-row"));
      const index = rows.findIndex((r) =>
        r.textContent?.includes("Override work item permissions"),
      );
      expect(rows[index - 1].textContent).toContain("Manage runs");
      expect(rows[index].classList.contains("is-sub")).toBe(true);
      expect(rows[index + 1].textContent).toContain("Scope");
    },
  );
});

describe("actorSummary", () => {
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
  });
});

const ALL_OFF: ActorPermissions = {
  ...CHAT_PERMISSIONS,
  createWorkItems: "off",
  editWorkItems: "off",
  manageRuns: "off",
};

describe("ChatStatusIcons", () => {
  test.each([
    [ALL_OFF, "none"],
    [CHAT_PERMISSIONS, "create"],
    [{ ...CHAT_PERMISSIONS, scope: "selected", editWorkItems: "ask" }, "create"],
    [{ ...CHAT_PERMISSIONS, scope: "all", editWorkItems: "ask" }, "create"],
    [{ ...CHAT_PERMISSIONS, createWorkItems: "ask", editWorkItems: "ask" }, "asks"],
    [{ ...ALL_OFF, editWorkItems: "allow" }, "asks"],
    [{ ...ALL_OFF, manageRuns: "allow", scope: "selected" }, "none"],
    [{ ...CHAT_PERMISSIONS, scope: "selected", editWorkItems: "allow" }, "edit-selected"],
    [{ ...CHAT_PERMISSIONS, scope: "all" }, "edit-all"],
    [{ ...ALL_OFF, manageRuns: "allow", scope: "all" }, "none"],
    [{ ...ALL_OFF, editWorkItems: "allow", scope: "all" }, "edit-all"],
    [{ ...ALL_OFF, manageRuns: "ask", scope: "all" }, "asks"],
  ] as [ActorPermissions, string][])("%j reaches %s", (permissions, reach) => {
    expect(chatReach(permissions)).toBe(reach);
  });

  test("a new chat shows the create icon", () => {
    const { container } = render(
      <ChatStatusIcons permissions={CHAT_PERMISSIONS} followedCount={0} />,
    );
    expect(container.querySelectorAll("[role=img]")).toHaveLength(1);
    expect(container.querySelector("[data-reach=create]")).toBeTruthy();
  });

  test("editing past its own items shows the pencil, marked for scope all", () => {
    const { container } = render(
      <ChatStatusIcons permissions={{ ...CHAT_PERMISSIONS, scope: "all" }} followedCount={0} />,
    );
    expect(container.querySelector("[data-reach=edit-all]")).toBeTruthy();
  });

  test("only asking shows the speech bubble", () => {
    const { container } = render(
      <ChatStatusIcons permissions={{ ...ALL_OFF, manageRuns: "ask" }} followedCount={0} />,
    );
    expect(container.querySelector("[data-reach=asks]")).toBeTruthy();
    expect(container.querySelectorAll("[role=img]")).toHaveLength(1);
  });

  test("the permission icon says its reach first, then every permission and the scope", () => {
    render(
      <ChatStatusIcons permissions={{ ...CHAT_PERMISSIONS, scope: "all" }} followedCount={0} />,
    );
    const icon = screen.getByRole("img");
    expect(icon.getAttribute("title")).toBe(icon.getAttribute("aria-label"));
    const label = icon.getAttribute("aria-label")!;
    expect(label.split("\n")[0]).toBe("Edits any work item");
    for (const permission of ACTOR_PERMISSIONS) expect(label).toContain(`${permission.label}: `);
    expect(label).toContain("Scope: All");
  });

  test.each([
    [ALL_OFF, false, "none"],
    [CHAT_PERMISSIONS, false, "none"],
    [CHAT_PERMISSIONS, true, "none"],
    [{ ...CHAT_PERMISSIONS, manageRuns: "allow" }, false, "runs"],
    [{ ...CHAT_PERMISSIONS, manageRuns: "allow" }, true, "override"],
  ] as [ActorPermissions, boolean, string][])(
    "%j with override %s runs %s",
    (p, override, runs) => {
      expect(chatRuns(p, override)).toBe(runs);
    },
  );

  test("managing runs shows the grey flame between the eye and the reach icon", () => {
    render(
      <ChatStatusIcons
        permissions={{ ...CHAT_PERMISSIONS, manageRuns: "allow" }}
        followedCount={1}
      />,
    );
    const icons = screen.getAllByRole("img");
    expect(icons.map((i) => i.getAttribute("data-runs") ?? i.getAttribute("data-reach"))).toEqual([
      null,
      "runs",
      "create",
    ]);
    expect(icons[1].getAttribute("aria-label")).toBe(
      "Manages runs as each work item's own permissions say",
    );
  });

  test("the override colours the flame, and does nothing to it without Manage runs on Allow", () => {
    const { container, rerender } = render(
      <ChatStatusIcons
        permissions={{ ...CHAT_PERMISSIONS, manageRuns: "allow" }}
        followedCount={0}
        overrideWorkItemPermissions
      />,
    );
    expect(container.querySelector("[data-runs=override]")).toBeTruthy();
    rerender(
      <ChatStatusIcons
        permissions={CHAT_PERMISSIONS}
        followedCount={0}
        overrideWorkItemPermissions
      />,
    );
    expect(container.querySelector("[data-runs]")).toBeNull();
  });

  test("only Manage runs on Allow shows the flame alone", () => {
    render(<ChatStatusIcons permissions={{ ...ALL_OFF, manageRuns: "allow" }} followedCount={0} />);
    expect(screen.getAllByRole("img").map((i) => i.getAttribute("data-runs"))).toEqual(["runs"]);
  });

  test("an icon a chat does not have leaves no gap", () => {
    const { container } = render(
      <ChatStatusIcons permissions={CHAT_PERMISSIONS} followedCount={0} />,
    );
    const kids = [...container.querySelector(".chat-status-icons")!.children];
    expect(kids).toHaveLength(1);
    expect(kids[0].getAttribute("data-reach")).toBe("create");
  });

  test("a schedule's chat shows the clock naming it first, even with nothing else to show", () => {
    const { rerender } = render(
      <ChatStatusIcons permissions={CHAT_PERMISSIONS} followedCount={1} scheduleName="Nightly" />,
    );
    const icons = screen.getAllByRole("img");
    expect(icons[0].getAttribute("aria-label")).toBe("Started by the schedule Nightly");
    expect(icons).toHaveLength(3);
    rerender(<ChatStatusIcons permissions={ALL_OFF} followedCount={0} scheduleName="Nightly" />);
    expect(screen.getAllByRole("img").map((i) => i.getAttribute("aria-label"))).toEqual([
      "Started by the schedule Nightly",
    ]);
  });

  test("all Off and no follows shows nothing", () => {
    const { container } = render(<ChatStatusIcons permissions={ALL_OFF} followedCount={0} />);
    expect(container.firstChild).toBeNull();
  });

  test("a chat without permissions shows no permission icon", () => {
    const { container } = render(<ChatStatusIcons permissions={undefined} followedCount={0} />);
    expect(container.firstChild).toBeNull();
  });

  test("following shows the eye, alone when everything is Off", () => {
    render(<ChatStatusIcons permissions={ALL_OFF} followedCount={3} />);
    const eye = screen.getByRole("img", { name: "Following 3 work items" });
    expect(eye.getAttribute("title")).toBe("Following 3 work items");
    expect(screen.getAllByRole("img")).toHaveLength(1);
  });

  test("the eye comes before the permission icon, and one item reads in the singular", () => {
    render(<ChatStatusIcons permissions={CHAT_PERMISSIONS} followedCount={1} />);
    const icons = screen.getAllByRole("img");
    expect(icons).toHaveLength(2);
    expect(icons[0].getAttribute("aria-label")).toBe("Following 1 work item");
    expect(icons[1].getAttribute("data-reach")).toBe("create");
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
