import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { render, screen, waitFor, fireEvent, cleanup, within } from "@testing-library/react";
import { MemoryRouter, Routes, Route } from "react-router";
import { AuthContext } from "../../hooks/useAuth";
import { NodeType, EdgeType, RecoveryPolicy } from "../../types";
import LoopEditor from "./index";
import { chooseFromLoopMenu } from "../../test-support";
import { WorkItemHubProvider } from "../../hooks/useWorkItemHub";

// The minimap measures the canvas, which jsdom cannot.
vi.mock("@xyflow/react", async (importOriginal) => ({
  ...(await importOriginal<typeof import("@xyflow/react")>()),
  MiniMap: () => null,
}));

// React Flow reads a node's transform through DOMMatrixReadOnly, which jsdom lacks.
class DOMMatrixReadOnlyStub {
  m22 = 1;
  m41 = 0;
  m42 = 0;
}
(window as unknown as { DOMMatrixReadOnly: unknown }).DOMMatrixReadOnly ??= DOMMatrixReadOnlyStub;

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const group = (collapsed: boolean) => ({ id: "g1", name: "Summarize", collapsed });

function loop(collapsed: boolean) {
  return {
    id: "tpl-1",
    name: "Dev Loop",
    description: "",
    version: 3,
    recoveryPolicy: RecoveryPolicy.AutoResume,
    nodes: [
      {
        id: "n-start",
        type: NodeType.Start,
        label: "Initialize",
        config: { __pos: { x: 0, y: 400 } },
      },
      {
        id: "n-brief",
        type: NodeType.Prompt,
        label: "Summary Brief",
        config: {
          prompt: "Write the changelog entry",
          __pos: { x: 300, y: 0 },
          __group: group(collapsed),
        },
      },
      {
        id: "n-ai",
        type: NodeType.AI,
        label: "Summarize",
        config: {
          prompt: "Summarize the diff",
          __pos: { x: 600, y: 0 },
          __group: group(collapsed),
        },
      },
      {
        id: "n-under",
        type: NodeType.Cmd,
        label: "Lint",
        config: { command: "npm run lint", __pos: { x: 400, y: 110 } },
      },
      {
        id: "n-end",
        type: NodeType.Cleanup,
        label: "Tidy Up",
        config: { __pos: { x: 900, y: 400 } },
      },
    ],
    edges: [
      { id: "e-1", sourceNodeId: "n-start", targetNodeId: "n-brief", edgeType: EdgeType.OnSuccess },
      { id: "e-2", sourceNodeId: "n-brief", targetNodeId: "n-ai", edgeType: EdgeType.OnSuccess },
      { id: "e-3", sourceNodeId: "n-ai", targetNodeId: "n-end", edgeType: EdgeType.OnSuccess },
      { id: "e-4", sourceNodeId: "n-start", targetNodeId: "n-under", edgeType: EdgeType.OnSuccess },
    ],
    createdAt: "2025-01-01T00:00:00Z",
    updatedAt: "2025-01-01T00:00:00Z",
    isArchived: false,
  };
}

async function openLoop(collapsed: boolean, path = "/loop-editor/tpl-1") {
  vi.stubGlobal(
    "fetch",
    vi.fn(async (url: string, init?: RequestInit) => {
      const u = String(url);
      const sent = init?.body ? JSON.parse(init.body as string) : undefined;
      const body = u.includes("/upgrade-document")
        ? { document: sent.document }
        : u.includes("/validate")
          ? { valid: true, errors: [] }
          : init?.method === "PUT"
            ? { ...loop(collapsed), version: 4 }
            : u.includes("versions/1")
              ? { ...loop(collapsed), version: 1 }
              : u.includes("/versions")
                ? [
                    {
                      id: "v1-id",
                      loopTemplateId: "tpl-1",
                      versionNumber: 1,
                      createdAt: "2025-01-01T00:00:00Z",
                      nodeCount: 4,
                      edgeCount: 3,
                    },
                  ]
                : u.includes("/looptemplates")
                  ? [loop(collapsed)]
                  : null;
      return { ok: true, status: 200, text: () => Promise.resolve(JSON.stringify(body)) };
    }),
  );
  render(
    <MemoryRouter initialEntries={[path]}>
      <AuthContext.Provider
        value={{
          user: { id: "1", username: "test", createdAt: "" },
          token: "test-token",
          isAuthenticated: true,
          isLoading: false,
          login: vi.fn(),
          logout: vi.fn(),
        }}
      >
        <Routes>
          <Route path="/loop-editor/:templateId?" element={<LoopEditor />} />
        </Routes>
      </AuthContext.Provider>
    </MemoryRouter>,
    { wrapper: WorkItemHubProvider },
  );
  if (path === "/loop-editor/tpl-1") {
    await waitFor(() => expect(screen.getByText("Initialize")).toBeTruthy());
  } else {
    await screen.findByText("Dev Loop");
  }
}

const canvas = () => document.querySelector(".loop-canvas-container") as HTMLElement;
const nodeShown = (label: string) => screen.queryByText(label) !== null;
const transformOf = (id: string) =>
  (document.querySelector(`.react-flow__node[data-id="${id}"]`) as HTMLElement).style.transform;

describe("groups on the canvas", () => {
  test("a collapsed group is one box with its name and count, and expanding it shows its nodes", async () => {
    await openLoop(true);

    const box = screen.getByTestId("loop-group-g1");
    expect(within(box).getByText("Summarize")).toBeTruthy();
    expect(within(box).getByText("2 nodes")).toBeTruthy();
    expect(nodeShown("Summary Brief")).toBe(false);

    fireEvent.click(screen.getByRole("button", { name: "Expand group Summarize" }));
    await waitFor(() => expect(nodeShown("Summary Brief")).toBe(true));
    expect(screen.getByTestId("loop-group-g1").className).toContain("loop-group-expanded");

    fireEvent.click(screen.getByRole("button", { name: "Collapse group Summarize" }));
    await waitFor(() => expect(nodeShown("Summary Brief")).toBe(false));
  });

  test("opening a group pushes aside only what it covers, and closing it puts that back", async () => {
    await openLoop(true);
    const ids = ["n-start", "n-under", "n-end"];
    const before = ids.map(transformOf);

    fireEvent.click(screen.getByRole("button", { name: "Expand group Summarize" }));
    await waitFor(() => expect(nodeShown("Summary Brief")).toBe(true));
    const open = ids.map(transformOf);
    expect(open[0]).toBe(before[0]);
    expect(open[2]).toBe(before[2]);
    expect(open[1]).not.toBe(before[1]);

    fireEvent.click(screen.getByRole("button", { name: "Collapse group Summarize" }));
    await waitFor(() => expect(nodeShown("Summary Brief")).toBe(false));
    await waitFor(() => expect(ids.map(transformOf)).toEqual(before));
    // Opening a group is not a Tidy up: nothing to undo.
    expect(
      (screen.getByRole("button", { name: "Undo layout" }) as HTMLButtonElement).disabled,
    ).toBe(true);
  });

  test("saving in between does not forget what opening pushed aside", async () => {
    await openLoop(true);
    const ids = ["n-start", "n-under", "n-end"];
    const before = ids.map(transformOf);

    fireEvent.click(screen.getByRole("button", { name: "Expand group Summarize" }));
    await waitFor(() => expect(nodeShown("Summary Brief")).toBe(true));
    expect(transformOf("n-under")).not.toBe(before[1]);

    const header = document.querySelector(".loop-editor-header") as HTMLElement;
    fireEvent.click(within(header).getByRole("button", { name: "Save" }));
    fireEvent.click(await screen.findByText("Save changes"));
    await waitFor(() => expect(header.textContent).not.toContain("Unsaved changes"));

    fireEvent.click(screen.getByRole("button", { name: "Collapse group Summarize" }));
    await waitFor(() => expect(nodeShown("Summary Brief")).toBe(false));
    await waitFor(() => expect(ids.map(transformOf)).toEqual(before));
  });

  test("Undo layout after a Tidy up and opening a group leaves the closed group's room right", async () => {
    await openLoop(true);
    const before = transformOf("n-under");

    fireEvent.click(screen.getByRole("button", { name: "Tidy up" }));
    await waitFor(() => expect(transformOf("n-under")).not.toBe(before));
    fireEvent.click(screen.getByRole("button", { name: "Expand group Summarize" }));
    await waitFor(() => expect(nodeShown("Summary Brief")).toBe(true));
    fireEvent.click(screen.getByRole("button", { name: "Undo layout" }));
    await waitFor(() => expect(screen.getByRole("button", { name: "Undo layout" })).toBeTruthy());

    fireEvent.click(screen.getByRole("button", { name: "Collapse group Summarize" }));
    await waitFor(() => expect(nodeShown("Summary Brief")).toBe(false));
    await waitFor(() => expect(transformOf("n-under")).toBe(before));
  });

  test("a group can be renamed and taken apart", async () => {
    await openLoop(false);

    fireEvent.click(screen.getByRole("button", { name: "More actions for group Summarize" }));
    fireEvent.click(screen.getByRole("button", { name: "Rename group Summarize" }));
    const input = screen.getByRole("textbox", { name: "Group name" });
    fireEvent.change(input, { target: { value: "Changelog" } });
    fireEvent.keyDown(input, { key: "Enter" });
    await waitFor(() =>
      expect(within(screen.getByTestId("loop-group-g1")).getByText("Changelog")).toBeTruthy(),
    );

    fireEvent.click(screen.getByRole("button", { name: "More actions for group Changelog" }));
    fireEvent.click(screen.getByRole("button", { name: "Ungroup Changelog" }));
    await waitFor(() => expect(screen.queryByTestId("loop-group-g1")).toBeNull());
    expect(nodeShown("Summary Brief")).toBe(true);
  });
});

describe("finding a node", { timeout: 15000 }, () => {
  test("Ctrl+F opens the find box; a label and a prompt text each find their node", async () => {
    await openLoop(false);
    expect(screen.queryByRole("search")).toBeNull();

    fireEvent.keyDown(canvas(), { key: "f", ctrlKey: true });
    const box = await screen.findByRole("searchbox", { name: "Find a node" });

    fireEvent.change(box, { target: { value: "tidy" } });
    expect(await screen.findByText("1 of 1")).toBeTruthy();
    await waitFor(() =>
      expect(
        document
          .querySelector('.react-flow__node[data-id="n-end"]')
          ?.classList.contains("selected"),
      ).toBe(true),
    );

    fireEvent.change(box, { target: { value: "changelog entry" } });
    expect(await screen.findByText("1 of 1")).toBeTruthy();
    await waitFor(() =>
      expect(
        document
          .querySelector('.react-flow__node[data-id="n-brief"]')
          ?.classList.contains("selected"),
      ).toBe(true),
    );

    fireEvent.change(box, { target: { value: "nothing like this" } });
    expect(await screen.findByText("No match")).toBeTruthy();
  });

  test("Enter steps through the hits, Shift+Enter back", async () => {
    await openLoop(false);
    fireEvent.keyDown(canvas(), { key: "F", metaKey: true });
    const box = await screen.findByRole("searchbox", { name: "Find a node" });

    fireEvent.change(box, { target: { value: "summar" } });
    expect(await screen.findByText("1 of 2")).toBeTruthy();
    fireEvent.keyDown(box, { key: "Enter" });
    expect(screen.getByText("2 of 2")).toBeTruthy();
    fireEvent.keyDown(box, { key: "Enter", shiftKey: true });
    expect(screen.getByText("1 of 2")).toBeTruthy();

    fireEvent.keyDown(box, { key: "Escape" });
    expect(screen.queryByRole("search")).toBeNull();
  });

  test("typing points at a hit in a collapsed group; only Enter opens it", async () => {
    await openLoop(true);
    expect(nodeShown("Summary Brief")).toBe(false);
    const header = document.querySelector(".loop-editor-header") as HTMLElement;
    const loose = ["n-start", "n-end"];
    const looseBefore = loose.map(transformOf);

    fireEvent.keyDown(canvas(), { key: "f", ctrlKey: true });
    const box = await screen.findByRole("searchbox", { name: "Find a node" });
    fireEvent.change(box, { target: { value: "changelog" } });
    expect(await screen.findByText("1 of 1")).toBeTruthy();

    expect(nodeShown("Summary Brief")).toBe(false);
    expect(screen.getByTestId("loop-group-g1").className).toContain("loop-group-collapsed");
    expect(within(header).queryByText("Unsaved changes")).toBeNull();

    fireEvent.keyDown(box, { key: "Enter" });
    await waitFor(() => expect(nodeShown("Summary Brief")).toBe(true));
    expect(screen.getByTestId("loop-group-g1").className).toContain("loop-group-expanded");
    // Opening it for the hit moves nothing that the frame does not cover.
    expect(loose.map(transformOf)).toEqual(looseBefore);
  });

  test("in a read-only version Enter keeps stepping and never opens a group", async () => {
    await openLoop(true, "/loop-editor");
    chooseFromLoopMenu("Dev Loop", "Versions");
    fireEvent.click(await screen.findByText("v1"));
    await screen.findByText(/read-only/i);
    await waitFor(() => expect(screen.getByTestId("loop-group-g1")).toBeTruthy());

    fireEvent.keyDown(canvas(), { key: "f", ctrlKey: true });
    const box = await screen.findByRole("searchbox", { name: "Find a node" });
    fireEvent.change(box, { target: { value: "summar" } });
    expect(await screen.findByText("1 of 2")).toBeTruthy();

    fireEvent.keyDown(box, { key: "Enter" });
    expect(screen.getByText("2 of 2")).toBeTruthy();
    fireEvent.keyDown(box, { key: "Enter" });
    expect(screen.getByText("1 of 2")).toBeTruthy();
    expect(screen.getByTestId("loop-group-g1").className).toContain("loop-group-collapsed");
  });

  test("Ctrl+F inside a text field is left to the field", async () => {
    await openLoop(false);
    const outside = document.createElement("input");
    canvas().appendChild(outside);
    fireEvent.keyDown(outside, { key: "f", ctrlKey: true });
    expect(screen.queryByRole("search")).toBeNull();
  });

  test("Ctrl+Shift+Z does not undo a tidy-up", async () => {
    await openLoop(false);
    fireEvent.click(screen.getByRole("button", { name: "Tidy up" }));
    const undo = screen.getByRole("button", { name: "Undo layout" }) as HTMLButtonElement;
    await waitFor(() => expect(undo.disabled).toBe(false));
    fireEvent.keyDown(canvas(), { key: "z", ctrlKey: true, shiftKey: true });
    expect(undo.disabled).toBe(false);
  });
});

describe("tidying up", () => {
  test("Tidy up lays the nodes out and Undo, or Ctrl+Z, puts them back", async () => {
    await openLoop(false);
    const before = ["n-start", "n-brief", "n-ai", "n-end"].map(transformOf);
    const undo = screen.getByRole("button", { name: "Undo layout" }) as HTMLButtonElement;
    expect(undo.disabled).toBe(true);

    fireEvent.click(screen.getByRole("button", { name: "Tidy up" }));
    await waitFor(() => expect(transformOf("n-end")).not.toBe(before[3]));
    expect(undo.disabled).toBe(false);

    fireEvent.click(undo);
    await waitFor(() =>
      expect(["n-start", "n-brief", "n-ai", "n-end"].map(transformOf)).toEqual(before),
    );
    expect(undo.disabled).toBe(true);

    fireEvent.click(screen.getByRole("button", { name: "Tidy up" }));
    await waitFor(() => expect(transformOf("n-end")).not.toBe(before[3]));
    fireEvent.keyDown(canvas(), { key: "z", ctrlKey: true });
    await waitFor(() =>
      expect(["n-start", "n-brief", "n-ai", "n-end"].map(transformOf)).toEqual(before),
    );
  });
});

describe("grouping the selection", () => {
  test("Group is off while nothing is selected (picking two nodes is checked in the GroupingTheSelection story)", async () => {
    await openLoop(false);
    const groupButton = screen.getByRole("button", { name: "Group" }) as HTMLButtonElement;
    expect(groupButton.disabled).toBe(true);
  });
});

describe("the floating toolbar", () => {
  test("is on the canvas of an open loop with its node types ready to drag", async () => {
    await openLoop(false);
    const palette = document.querySelector(".node-palette") as HTMLElement;
    expect(palette).not.toBeNull();
    expect(palette.classList.contains("palette-disabled")).toBe(false);
    expect(palette.querySelector(".palette-item")?.getAttribute("draggable")).toBe("true");
  });
});

describe("the header bar", () => {
  test("shows the loop's name and version with Save, Versions and Export, and no sidebar Save", async () => {
    await openLoop(false);

    const header = document.querySelector(".loop-editor-header") as HTMLElement;
    expect(within(header).getByText("Dev Loop")).toBeTruthy();
    expect(within(header).getByText("v3")).toBeTruthy();
    for (const name of ["Save", "Versions", "⬆ Export"]) {
      expect(within(header).getByRole("button", { name })).toBeTruthy();
    }
    expect(document.querySelector(".loop-editor-sidebar")?.textContent).not.toContain("Export");
    expect(
      within(document.querySelector(".loop-editor-sidebar")!).queryByRole("button", {
        name: "Save",
      }),
    ).toBeNull();
  });

  test("says Saved until the loop changes, then Unsaved changes", async () => {
    await openLoop(false);
    const header = document.querySelector(".loop-editor-header") as HTMLElement;
    expect(within(header).getByText("Saved")).toBeTruthy();

    fireEvent.click(screen.getByRole("button", { name: "Collapse group Summarize" }));

    await waitFor(() => expect(within(header).getByText("Unsaved changes")).toBeTruthy());
  });
});

describe("the loops list", () => {
  test("opens a loop on a click, and keeps Archive, Clone and Versions in a menu", async () => {
    await openLoop(false, "/loop-editor");
    const sidebar = within(document.querySelector(".loop-editor-sidebar") as HTMLElement);
    expect(screen.queryByText("Initialize")).toBeNull();

    fireEvent.click(sidebar.getByText("Dev Loop"));
    await waitFor(() => expect(screen.getByText("Initialize")).toBeTruthy());

    expect(sidebar.queryByRole("button", { name: "Archive" })).toBeNull();
    expect(sidebar.queryByRole("button", { name: "Clone" })).toBeNull();

    fireEvent.click(sidebar.getByRole("button", { name: "Actions for Dev Loop" }));
    const menu = within(screen.getByRole("menu"));
    expect(menu.getAllByRole("menuitem").map((item) => item.textContent)).toEqual([
      "Archive",
      "Clone",
      "Versions",
    ]);
  });
});
