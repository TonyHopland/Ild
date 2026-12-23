import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { render, screen, waitFor, fireEvent, cleanup, within, act } from "@testing-library/react";
import { MemoryRouter, Routes, Route, useLocation } from "react-router";
import { AuthContext } from "../../hooks/useAuth";
import { NodeType, EdgeType } from "../../types";
import LoopEditor from "./index";
import { setCurrentChatSessionId } from "../../services/chatSessionStore";
import { WorkItemHubProvider } from "../../hooks/useWorkItemHub";
import { chooseFromLoopMenu } from "../../test-support";

const mockMounts = vi.fn();
const mockHandlers = vi.hoisted(() => ({}) as Record<string, (msg: { payload: unknown }) => void>);

vi.mock("../../hooks/useSignalR", () => ({
  useSignalR: () => ({
    connectionState: "connected",
    on: (event: string, handler: (msg: { payload: unknown }) => void) => {
      mockHandlers[event] = handler;
    },
    off: (event: string) => {
      delete mockHandlers[event];
    },
    invoke: vi.fn(() => Promise.resolve()),
  }),
}));

vi.mock("@xyflow/react", async (importOriginal) => {
  const actual = await importOriginal<typeof import("@xyflow/react")>();
  const React = await import("react");
  return {
    ...actual,
    ReactFlow: ({ nodes, children, onInit, onConnect }: any) => {
      React.useEffect(() => {
        mockMounts();
        onInit?.({ screenToFlowPosition: (p: any) => p, fitView: () => {} });
      }, []);
      return React.createElement(
        "div",
        { "data-testid": "react-flow" },
        ...(nodes ?? []).map((node: any) =>
          React.createElement("div", { key: node.id }, node.data?.label),
        ),
        React.createElement(
          "button",
          {
            "data-testid": "link-nodes",
            onClick: () => onConnect?.({ source: nodes[0].id, target: nodes[1].id }),
          },
          "link",
        ),
        children,
      );
    },
    Background: () => null,
    Controls: () => null,
    MiniMap: () => null,
    Panel: ({ children }: any) => React.createElement("div", null, children),
  };
});

vi.mock("../../components/LoopHighlightLayer", () => ({
  LoopHighlightProvider: ({ children }: any) => children,
  LoopHighlightLayer: () => null,
}));

afterEach(() => {
  cleanup();
  vi.useRealTimers();
  vi.unstubAllGlobals();
  mockMounts.mockClear();
  setCurrentChatSessionId(null);
  for (const k of Object.keys(mockHandlers)) delete mockHandlers[k];
});

const NEW_ID = "22222222-2222-2222-2222-222222222222";

const makeLoop = (id: string, name: string) => ({
  id,
  name,
  description: "",
  version: 1,
  nodes: [
    { id: "n-start", type: NodeType.Start, label: "Initialize", config: {} },
    { id: "n-cleanup", type: NodeType.Cleanup, label: "Tidy Up", config: {} },
  ],
  edges: [
    { id: "e-1", sourceNodeId: "n-start", targetNodeId: "n-cleanup", edgeType: EdgeType.OnSuccess },
  ],
  createdAt: "2025-01-01T00:00:00Z",
  updatedAt: "2025-01-01T00:00:00Z",
});

function LocationProbe() {
  return <div data-testid="path">{useLocation().pathname}</div>;
}

function setup(
  initial: Array<ReturnType<typeof makeLoop>>,
  opts: { failReloadAfterCreate?: boolean; failGetById?: boolean } = {},
) {
  const stored = [...initial];
  let created = false;
  const calls: Array<{ url: string; method: string; body: any }> = [];
  const fetchMock = vi.fn(async (url: string, init?: RequestInit) => {
    const method = (init?.method as string) ?? "GET";
    const urlStr = String(url);
    const body = init?.body ? JSON.parse(init.body as string) : undefined;
    calls.push({ url: urlStr, method, body });
    const ok = (b: unknown) => ({
      ok: true,
      status: 200,
      text: () => Promise.resolve(JSON.stringify(b)),
    });
    if (method === "POST" && urlStr.includes("/upgrade-document"))
      return ok({ document: body.document });
    if (method === "POST" && urlStr.includes("/validate")) return ok({ valid: true, errors: [] });
    if (method === "POST" && urlStr.includes("/clone")) {
      stored.push(makeLoop("clone-id", "My Clone"));
      return ok({ id: "clone-id" });
    }
    if (method === "POST" && urlStr.endsWith("/looptemplates")) {
      created = true;
      stored.push({ ...makeLoop(NEW_ID, body.name), nodes: body.nodes, edges: body.edges });
      return ok({ id: NEW_ID });
    }
    if (method === "PUT" && urlStr.includes("/looptemplates/")) {
      return ok({ id: urlStr.split("/").pop(), version: 2, requestApplied: false });
    }
    if (method === "GET" && urlStr.endsWith(`/looptemplates/${NEW_ID}`)) {
      if (opts.failGetById) return { ok: false, status: 500, text: () => Promise.resolve("") };
      return ok(stored.find((t) => t.id === NEW_ID));
    }
    if (method === "GET" && urlStr.includes("/looptemplates") && !urlStr.includes("versions")) {
      if (opts.failReloadAfterCreate && created)
        return { ok: false, status: 500, text: () => Promise.resolve("") };
      return ok(stored);
    }
    if (method === "GET" && urlStr.endsWith("/versions"))
      return ok([
        {
          id: "v1-id",
          loopTemplateId: NEW_ID,
          versionNumber: 1,
          createdAt: "2025-01-01T00:00:00Z",
        },
      ]);
    if (method === "GET" && urlStr.endsWith("/versions/1")) {
      const { nodes, edges } = makeLoop(NEW_ID, "");
      return ok({ nodes, edges });
    }
    if (method === "GET" && urlStr.includes("/aiproviders")) return ok([]);
    return { ok: false, status: 500, text: () => Promise.resolve("") };
  });
  vi.stubGlobal("fetch", fetchMock);
  const authValue = {
    user: { id: "1", username: "test", createdAt: "" },
    token: "test-token",
    isAuthenticated: true,
    isLoading: false,
    login: vi.fn(),
    logout: vi.fn(),
  };
  render(
    <MemoryRouter initialEntries={["/loop-editor"]}>
      <AuthContext.Provider value={authValue}>
        <LocationProbe />
        <Routes>
          <Route path="/loop-editor/:templateId?" element={<LoopEditor />} />
        </Routes>
      </AuthContext.Provider>
    </MemoryRouter>,
    { wrapper: WorkItemHubProvider },
  );
  return calls;
}

// A node on the canvas, not the chip of the same name on the toolbar.
const nodeShown = (label: string) =>
  within(screen.getByTestId("react-flow"))
    .queryAllByText(label)
    .some((element) => !element.closest(".node-palette"));

const save = async () => {
  fireEvent.click(screen.getByText("Save"));
  fireEvent.click(await screen.findByText("Save changes"));
};

describe("Loop Editor first save of a new loop", () => {
  test("keeps the new loop open and selected, and a second save updates it", async () => {
    const calls = setup([]);
    await waitFor(() => expect(screen.getByText("New Template")).toBeTruthy());
    fireEvent.click(screen.getByText("New Template"));
    fireEvent.change(screen.getByPlaceholderText("Template name"), {
      target: { value: "Brand New" },
    });
    await waitFor(() => expect(screen.getByTestId("react-flow")).toBeTruthy());
    for (const type of [NodeType.Start, NodeType.Cleanup]) {
      fireEvent.drop(screen.getByTestId("react-flow").parentElement!, {
        dataTransfer: { files: [], getData: () => type },
      });
      await waitFor(() => expect(nodeShown(type)).toBe(true));
      await new Promise((r) => setTimeout(r, 5));
    }
    fireEvent.click(screen.getByTestId("link-nodes"));
    fireEvent.click(await screen.findByText("Connect"));
    const mountsBefore = mockMounts.mock.calls.length;

    // So that the "Saved!" timer the save starts can be run without waiting for it.
    vi.useFakeTimers({ shouldAdvanceTime: true });
    await save();
    await waitFor(() =>
      expect(screen.getByTestId("path").textContent).toBe(`/loop-editor/${NEW_ID}`),
    );
    await waitFor(() =>
      expect(document.querySelector(".loop-list-item.active")?.textContent).toContain("Brand New"),
    );

    expect(
      calls.filter((c) => c.method === "POST" && c.url.endsWith("/looptemplates")),
    ).toHaveLength(1);
    expect(screen.getByTestId("react-flow")).toBeTruthy();
    expect(nodeShown(NodeType.Start)).toBe(true);
    // The canvas was not remounted, so the viewport is untouched.
    expect(mockMounts.mock.calls.length).toBe(mountsBefore);

    // Still open after the "Saved!" timer has run.
    await waitFor(() => expect(screen.getByText("Saved!")).toBeTruthy());
    await act(() => vi.advanceTimersByTimeAsync(3200));
    vi.useRealTimers();
    expect(screen.queryByText("Saved!")).toBeNull();
    expect(screen.getByTestId("react-flow")).toBeTruthy();
    expect(screen.getByTestId("path").textContent).toBe(`/loop-editor/${NEW_ID}`);

    await save();
    await waitFor(() =>
      expect(
        calls.some((c) => c.method === "PUT" && c.url.endsWith(`/looptemplates/${NEW_ID}`)),
      ).toBe(true),
    );
    expect(
      calls.filter((c) => c.method === "POST" && c.url.endsWith("/looptemplates")),
    ).toHaveLength(1);
    expect(screen.getByTestId("react-flow")).toBeTruthy();
    expect(mockMounts.mock.calls.length).toBe(mountsBefore);
  });
});

describe("Loop Editor save after clone", () => {
  test("a cloned loop opened and saved updates the clone and stays open", async () => {
    const calls = setup([makeLoop("orig-id", "Original")]);
    await waitFor(() => expect(screen.getByText("Original")).toBeTruthy());
    chooseFromLoopMenu("Original", "Clone");
    fireEvent.change(screen.getByPlaceholderText(/clone name/i), { target: { value: "My Clone" } });
    fireEvent.click(screen.getByText("Clone"));
    await waitFor(() => expect(screen.getByText("My Clone")).toBeTruthy());

    fireEvent.click(screen.getByText("My Clone"));
    await waitFor(() => expect(screen.getByText("Initialize")).toBeTruthy());
    await save();
    await waitFor(() =>
      expect(
        calls.some((c) => c.method === "PUT" && c.url.endsWith("/looptemplates/clone-id")),
      ).toBe(true),
    );
    await waitFor(() => expect(screen.getByText("Saved!")).toBeTruthy());
    expect(screen.getByText("Initialize")).toBeTruthy();
    expect(screen.getByTestId("path").textContent).toBe("/loop-editor/clone-id");
  });
});

const documentOf = (name: string) => ({
  $schema: "ild-loop-template/v2",
  name,
  description: "",
  recoveryPolicy: "AutoResume",
  nodes: [
    { id: "n-start", type: NodeType.Start, label: "Boot Up", config: {} },
    { id: "n-cleanup", type: NodeType.Cleanup, label: "Wind Down", config: {} },
  ],
  edges: [
    {
      id: "e-1",
      sourceNodeId: "n-start",
      targetNodeId: "n-cleanup",
      edgeType: EdgeType.OnSuccess,
      name: null,
    },
  ],
});

const postCount = (calls: Array<{ url: string; method: string }>) =>
  calls.filter((c) => c.method === "POST" && c.url.endsWith("/looptemplates")).length;

describe("Loop Editor save after import", () => {
  test("a document loaded into a new canvas is created on save, stays open, then updates", async () => {
    const calls = setup([]);
    setCurrentChatSessionId("s1");
    await waitFor(() => expect(screen.getByText("New Template")).toBeTruthy());
    fireEvent.click(screen.getByText("New Template"));
    await waitFor(() => expect(screen.getByTestId("react-flow")).toBeTruthy());
    await waitFor(() => expect(mockHandlers.ChatLoopUpdate).toBeTruthy());
    act(() => {
      mockHandlers.ChatLoopUpdate({
        payload: { chatSessionId: "s1", document: JSON.stringify(documentOf("Imported")) },
      });
    });
    await waitFor(() => expect(screen.getByText("Boot Up")).toBeTruthy());

    await save();
    await waitFor(() =>
      expect(screen.getByTestId("path").textContent).toBe(`/loop-editor/${NEW_ID}`),
    );
    expect(postCount(calls)).toBe(1);
    expect(screen.getByText("Boot Up")).toBeTruthy();

    await save();
    await waitFor(() =>
      expect(
        calls.some((c) => c.method === "PUT" && c.url.endsWith(`/looptemplates/${NEW_ID}`)),
      ).toBe(true),
    );
    expect(postCount(calls)).toBe(1);
  });

  test("a file imported from disk, opened from the list and saved, updates it", async () => {
    const calls = setup([]);
    await waitFor(() => expect(screen.getByText("New Template")).toBeTruthy());
    const input = document.querySelector('input[type="file"]') as HTMLInputElement;
    const file = new File([JSON.stringify(documentOf("From File"))], "from-file.json", {
      type: "application/json",
    });
    fireEvent.change(input, { target: { files: [file] } });
    await waitFor(() => expect(postCount(calls)).toBe(1));
    await waitFor(() => expect(screen.getByText("From File")).toBeTruthy());

    fireEvent.click(screen.getByText("From File"));
    await waitFor(() => expect(screen.getByText("Boot Up")).toBeTruthy());
    await save();
    await waitFor(() =>
      expect(
        calls.some((c) => c.method === "PUT" && c.url.endsWith(`/looptemplates/${NEW_ID}`)),
      ).toBe(true),
    );
    expect(postCount(calls)).toBe(1);
    expect(screen.getByText("Boot Up")).toBeTruthy();
  });
});

describe("Loop Editor first save when the list reload fails", () => {
  test.each([
    ["the saved loop can be fetched by id", false],
    ["the saved loop cannot be fetched either", true],
  ])("the created id is still adopted when %s", async (_, failGetById) => {
    const calls = setup([], { failReloadAfterCreate: true, failGetById });
    await waitFor(() => expect(screen.getByText("New Template")).toBeTruthy());
    fireEvent.click(screen.getByText("New Template"));
    fireEvent.change(screen.getByPlaceholderText("Template name"), {
      target: { value: "Brand New" },
    });
    for (const type of [NodeType.Start, NodeType.Cleanup]) {
      fireEvent.drop(screen.getByTestId("react-flow").parentElement!, {
        dataTransfer: { files: [], getData: () => type },
      });
      await waitFor(() => expect(nodeShown(type)).toBe(true));
      await new Promise((r) => setTimeout(r, 5));
    }
    fireEvent.click(screen.getByTestId("link-nodes"));
    fireEvent.click(await screen.findByText("Connect"));
    const mountsBefore = mockMounts.mock.calls.length;

    await save();
    await waitFor(() =>
      expect(screen.getByTestId("path").textContent).toBe(`/loop-editor/${NEW_ID}`),
    );
    expect(screen.getByTestId("react-flow")).toBeTruthy();
    expect(mockMounts.mock.calls.length).toBe(mountsBefore);
    expect(
      calls.some((c) => c.method === "GET" && c.url.endsWith(`/looptemplates/${NEW_ID}`)),
    ).toBe(true);
    if (failGetById) {
      expect(screen.getByText("Failed to load the saved loop.")).toBeTruthy();
      expect(screen.getByText("New")).toBeTruthy();
    } else {
      expect(screen.queryByText("Failed to load the saved loop.")).toBeNull();
      // Fetched by id, the open loop is the saved one: the header shows its version.
      expect(screen.getByText("v1")).toBeTruthy();
    }

    await save();
    await waitFor(() =>
      expect(
        calls.some((c) => c.method === "PUT" && c.url.endsWith(`/looptemplates/${NEW_ID}`)),
      ).toBe(true),
    );
    expect(postCount(calls)).toBe(1);
    // The second save keeps the name it was given instead of falling back to "Untitled".
    const put = calls.find((c) => c.method === "PUT");
    expect(put!.body.name).toBe("Brand New");
    expect(screen.getByTestId("react-flow")).toBeTruthy();
    expect(mockMounts.mock.calls.length).toBe(mountsBefore);
  });
});

/** A new loop saved while the list cannot be reloaded, with its version history shown. */
async function versionsOfUnlistedLoop() {
  setup([], { failReloadAfterCreate: true });
  fireEvent.click(await screen.findByText("New Template"));
  fireEvent.change(screen.getByPlaceholderText("Template name"), {
    target: { value: "Brand New" },
  });
  for (const type of [NodeType.Start, NodeType.Cleanup]) {
    fireEvent.drop(screen.getByTestId("react-flow").parentElement!, {
      dataTransfer: { files: [], getData: () => type },
    });
    await waitFor(() => expect(nodeShown(type)).toBe(true));
    await new Promise((r) => setTimeout(r, 5));
  }
  fireEvent.click(screen.getByTestId("link-nodes"));
  fireEvent.click(await screen.findByText("Connect"));
  await save();
  fireEvent.click(await screen.findByRole("button", { name: "Versions" }));
  await screen.findByText("Version History");
}

describe("an old version of a loop missing from the list", () => {
  const version = () => screen.getByText("v1", { selector: ".version-number" });

  test("is titled from the open loop", async () => {
    await versionsOfUnlistedLoop();

    fireEvent.click(version());

    await screen.findByText(/read-only/i);
    expect(screen.getByRole("heading", { name: "Brand New" })).toBeTruthy();
  });

  test("is refused with an error once another canvas is open", async () => {
    await versionsOfUnlistedLoop();
    fireEvent.click(screen.getByText("New Template"));

    fireEvent.click(version());

    await screen.findByText("Failed to load version: its loop is not in the list.");
    expect(screen.queryByText(/read-only/i)).toBeNull();
  });
});
