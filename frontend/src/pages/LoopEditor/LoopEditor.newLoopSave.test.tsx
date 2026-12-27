import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { render, screen, waitFor, fireEvent, cleanup, within, act } from "@testing-library/react";
import {
  MemoryRouter,
  Routes,
  Route,
  useLocation,
  useNavigate,
  type NavigateFunction,
} from "react-router";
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
    ReactFlow: ({ nodes, edges, children, onInit, onConnect, onNodeClick, onEdgeClick }: any) => {
      React.useEffect(() => {
        mockMounts();
        onInit?.({ screenToFlowPosition: (p: any) => p, fitView: () => {} });
      }, []);
      return React.createElement(
        "div",
        { "data-testid": "react-flow" },
        ...(nodes ?? []).map((node: any) =>
          React.createElement(
            "div",
            { key: node.id, onClick: (event: unknown) => onNodeClick?.(event, node) },
            node.data?.label,
          ),
        ),
        React.createElement(
          "button",
          {
            "data-testid": "link-nodes",
            onClick: () => onConnect?.({ source: nodes[0].id, target: nodes[1].id }),
          },
          "link",
        ),
        React.createElement(
          "button",
          { "data-testid": "pick-edge", onClick: () => onEdgeClick?.({}, edges[0]) },
          "pick",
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
  recoveryPolicy: "AutoResume",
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

/** Moves the router the way the browser's buttons and links elsewhere do. */
let go: NavigateFunction;

let currentPath = "";

function LocationProbe() {
  go = useNavigate();
  currentPath = useLocation().pathname;
  return <div data-testid="path">{currentPath}</div>;
}

function setup(
  initial: Array<ReturnType<typeof makeLoop>>,
  opts: {
    failReloadAfterCreate?: boolean;
    failGetById?: boolean;
    /** A save of a loop is answered once this resolves; with "fail", it is refused. */
    holdPut?: Promise<unknown>;
    /** A version's graph and an archive are answered once these resolve. */
    holdVersion?: Promise<unknown>;
    holdArchive?: Promise<unknown>;
  } = {},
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
      if ((await opts.holdPut) === "fail")
        return { ok: false, status: 500, text: () => Promise.resolve("") };
      const at = stored.findIndex((t) => urlStr.endsWith(`/${t.id}`));
      stored[at] = { ...stored[at], ...body, version: 2 };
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
    if (method === "POST" && urlStr.endsWith("/archive")) {
      await opts.holdArchive;
      return ok({});
    }
    if (method === "GET" && urlStr.endsWith("/versions"))
      return ok([
        {
          id: "v1-id",
          loopTemplateId: urlStr.split("/").reverse()[1],
          versionNumber: 1,
          createdAt: "2025-01-01T00:00:00Z",
        },
      ]);
    if (method === "GET" && urlStr.endsWith("/versions/1")) {
      await opts.holdVersion;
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

const path = () => screen.getByTestId("path").textContent;
const activeLoop = () => document.querySelector(".loop-list-item.active")?.textContent ?? "";

const loopA = makeLoop("a-id", "Loop A");
const loopB = {
  ...makeLoop("b-id", "Loop B"),
  nodes: [
    { id: "n-start", type: NodeType.Start, label: "B Start", config: {} },
    { id: "n-cleanup", type: NodeType.Cleanup, label: "B End", config: {} },
  ],
};

const openLoop = async (name: string, label: string) => {
  fireEvent.click(await screen.findByText(name, { selector: ".loop-list-item-name" }));
  await waitFor(() => expect(nodeShown(label)).toBe(true));
};

/** A request held until released. */
const held = () => {
  let resolve: (value?: string) => void = () => {};
  const promise = new Promise<string | undefined>((done) => (resolve = done));
  return { promise, release: (value?: string) => act(async () => resolve(value)) };
};

const puts = (calls: Array<{ method: string }>) => calls.filter((c) => c.method === "PUT");

describe("Loop Editor save that ends after another loop is opened", () => {
  test("leaves that loop open, and the next save writes it", async () => {
    const { promise: holdPut, release } = held();
    const calls = setup([loopA, loopB], { holdPut });
    await openLoop("Loop B", "B Start");
    await openLoop("Loop A", "Initialize");
    await save();
    await waitFor(() => expect(puts(calls)).toHaveLength(1));

    await act(async () => go(-1));
    await waitFor(() => expect(nodeShown("B Start")).toBe(true));
    expect(screen.queryByRole("dialog")).toBeNull();
    await release();

    expect(path()).toBe("/loop-editor/b-id");
    expect(activeLoop()).toContain("Loop B");
    expect(screen.queryByText("Saved!")).toBeNull();
    await save();
    await waitFor(() => expect(puts(calls)).toHaveLength(2));
    const put = calls.filter((c) => c.method === "PUT")[1];
    expect(put.url).toContain("/looptemplates/b-id");
    expect(put.body.name).toBe("Loop B");
  });

  test("names the loop in the banner when the save then fails", async () => {
    const { promise: holdPut, release } = held();
    const calls = setup([loopA, loopB], { holdPut });
    await openLoop("Loop B", "B Start");
    await openLoop("Loop A", "Initialize");
    await save();
    await waitFor(() => expect(puts(calls)).toHaveLength(1));
    await act(async () => go(-1));

    await release("fail");

    expect(await screen.findByText(/^Failed to save "Loop A"/)).toBeTruthy();
    expect(nodeShown("B Start")).toBe(true);
  });

  test("warns when the saved loop was opened again and edited meanwhile", async () => {
    const { promise: holdPut, release } = held();
    setCurrentChatSessionId("s1");
    const calls = setup([loopA, loopB], { holdPut });
    await openLoop("Loop B", "B Start");
    await openLoop("Loop A", "Initialize");
    await save();
    await waitFor(() => expect(puts(calls)).toHaveLength(1));
    await act(async () => go(-1));
    await openLoop("Loop A", "Initialize");
    await edit("Loop A");

    await release();

    expect(await screen.findByText(/^Version 2 of this template was just saved\./)).toBeTruthy();
    expect(nodeShown("Boot Up")).toBe(true);
  });

  test("does not ask about the edits being saved", async () => {
    const { promise: holdPut, release } = held();
    setCurrentChatSessionId("s1");
    const calls = setup([loopA, loopB], { holdPut });
    await openLoop("Loop B", "B Start");
    await openLoop("Loop A", "Initialize");
    await edit("Loop A");
    await save();
    await waitFor(() => expect(puts(calls)).toHaveLength(1));

    await act(async () => go(-1));

    expect(discardQuestion()).toBeNull();
    await waitFor(() => expect(nodeShown("B Start")).toBe(true));
    await release();
  });

  test("opens what was saved when the question about that loop is answered after the save", async () => {
    const { promise: holdPut, release } = held();
    setCurrentChatSessionId("s1");
    const calls = setup([loopA, loopB], { holdPut });
    await openLoop("Loop A", "Initialize");
    await openLoop("Loop B", "B Start");
    await edit("Loop B");
    await save();
    await waitFor(() => expect(puts(calls)).toHaveLength(1));
    await act(async () => go(-1));
    await waitFor(() => expect(nodeShown("Initialize")).toBe(true));
    await edit("Loop A");
    fireEvent.click(screen.getByText("Loop B", { selector: ".loop-list-item-name" }));
    await waitFor(() => expect(discardQuestion()).not.toBeNull());

    await release();
    answer("Discard");

    await waitFor(() => expect(path()).toBe("/loop-editor/b-id"));
    expect(nodeShown("Boot Up")).toBe(true);
    expect(screen.getByText("v2", { selector: "span" })).toBeTruthy();
  });

  test("shows the new version when the saved loop was opened again meanwhile", async () => {
    const { promise: holdPut, release } = held();
    const calls = setup([loopA, loopB], { holdPut });
    await openLoop("Loop B", "B Start");
    await openLoop("Loop A", "Initialize");
    await save();
    await waitFor(() => expect(puts(calls)).toHaveLength(1));
    await act(async () => go(-1));
    await openLoop("Loop A", "Initialize");

    await release();

    await waitFor(() => expect(screen.getByText("v2", { selector: "span" })).toBeTruthy());
    expect(path()).toBe("/loop-editor/a-id");
  });

  test("closes the review of what was to be saved when another loop is opened first", async () => {
    const calls = setup([loopA, loopB]);
    await openLoop("Loop B", "B Start");
    await openLoop("Loop A", "Initialize");
    fireEvent.click(screen.getByText("Save"));
    await screen.findByText("Save changes");

    await act(async () => go(-1));

    await waitFor(() => expect(nodeShown("B Start")).toBe(true));
    expect(screen.queryByText("Save changes")).toBeNull();
    expect(puts(calls)).toHaveLength(0);
  });

  test("does not pull the user back to the editor they have left", async () => {
    const { promise: holdPut, release } = held();
    const calls = setup([loopA], { holdPut });
    await openLoop("Loop A", "Initialize");
    await save();
    await waitFor(() => expect(puts(calls)).toHaveLength(1));

    await act(async () => go("/taskboard"));
    await release();

    expect(currentPath).toBe("/taskboard");
  });
});

/** A chat's edit of the open loop, not saved. Needs the chat session "s1". */
async function edit(name: string) {
  await waitFor(() => expect(mockHandlers.ChatLoopUpdate).toBeTruthy());
  act(() =>
    mockHandlers.ChatLoopUpdate({
      payload: { chatSessionId: "s1", document: JSON.stringify(documentOf(name)) },
    }),
  );
  await waitFor(() => expect(nodeShown("Boot Up")).toBe(true));
}

async function editedLoopA() {
  setCurrentChatSessionId("s1");
  const calls = setup([loopA, loopB]);
  await openLoop("Loop A", "Initialize");
  await edit("Loop A");
  return calls;
}

const discardQuestion = () => screen.queryByRole("dialog", { name: "Discard unsaved changes?" });
const answer = (name: "Cancel" | "Discard") =>
  fireEvent.click(within(discardQuestion()!).getByRole("button", { name }));

describe("Loop Editor with unsaved edits", () => {
  test("asks before another loop is opened: Cancel keeps them, Discard opens it", async () => {
    await editedLoopA();
    const another = () => screen.getByText("Loop B", { selector: ".loop-list-item-name" });

    fireEvent.click(another());
    await waitFor(() => expect(discardQuestion()).not.toBeNull());
    answer("Cancel");

    await waitFor(() => expect(path()).toBe("/loop-editor/a-id"));
    expect(discardQuestion()).toBeNull();
    expect(nodeShown("Boot Up")).toBe(true);

    fireEvent.click(another());
    await waitFor(() => expect(discardQuestion()).not.toBeNull());
    answer("Discard");

    await waitFor(() => expect(nodeShown("B Start")).toBe(true));
    expect(path()).toBe("/loop-editor/b-id");
  });

  test("Cancel after Back puts the address of the open loop back", async () => {
    setCurrentChatSessionId("s1");
    setup([loopA, loopB]);
    await openLoop("Loop B", "B Start");
    await openLoop("Loop A", "Initialize");
    await edit("Loop A");

    await act(async () => go(-1));
    await waitFor(() => expect(discardQuestion()).not.toBeNull());
    answer("Cancel");

    await waitFor(() => expect(path()).toBe("/loop-editor/a-id"));
    expect(nodeShown("Boot Up")).toBe(true);
  });

  test("an old version that arrives after Back was pressed is dropped", async () => {
    const { promise: holdVersion, release } = held();
    setCurrentChatSessionId("s1");
    setup([loopA, loopB], { holdVersion });
    await openLoop("Loop B", "B Start");
    await openLoop("Loop A", "Initialize");
    await edit("Loop A");
    chooseFromLoopMenu("Loop A", "Versions");
    fireEvent.click(await screen.findByText("v1", { selector: ".version-number" }));
    await act(async () => go(-1));
    await waitFor(() => expect(discardQuestion()).not.toBeNull());

    await release();
    answer("Cancel");

    await waitFor(() => expect(path()).toBe("/loop-editor/a-id"));
    expect(screen.queryByText(/read-only/i)).toBeNull();
  });

  test("asks again before an archive closes a canvas edited while it ran", async () => {
    const { promise: holdArchive, release } = held();
    setCurrentChatSessionId("s1");
    const calls = setup([loopA], { holdArchive });
    await openLoop("Loop A", "Initialize");
    chooseFromLoopMenu("Loop A", "Archive");
    await waitFor(() => expect(calls.some((c) => c.url.endsWith("/archive"))).toBe(true));
    await edit("Loop A");

    await release();

    await waitFor(() => expect(discardQuestion()).not.toBeNull());
    answer("Cancel");
    expect(nodeShown("Boot Up")).toBe(true);
  });

  test.each([
    ["New Template", async () => void fireEvent.click(screen.getByText("New Template"))],
    ["Archive", async () => chooseFromLoopMenu("Loop A", "Archive")],
    [
      "an old version",
      async () => {
        chooseFromLoopMenu("Loop A", "Versions");
        fireEvent.click(await screen.findByText("v1", { selector: ".version-number" }));
      },
    ],
  ])("asks before %s discards them", async (_, action) => {
    const calls = await editedLoopA();

    await action();
    await waitFor(() => expect(discardQuestion()).not.toBeNull());
    answer("Cancel");

    expect(discardQuestion()).toBeNull();
    expect(nodeShown("Boot Up")).toBe(true);
    expect(calls.some((c) => c.url.endsWith("/archive"))).toBe(false);
  });
});

describe("Loop Editor canvas, list and address", () => {
  test("after an old version of another loop, the loop at the old address opens again", async () => {
    setup([loopA, { ...loopB, id: NEW_ID }]);
    await openLoop("Loop A", "Initialize");
    chooseFromLoopMenu("Loop B", "Versions");
    fireEvent.click(await screen.findByText("v1", { selector: ".version-number" }));
    await screen.findByText(/read-only/i);
    await waitFor(() => expect(path()).toBe(`/loop-editor/${NEW_ID}`));

    await openLoop("Loop A", "Initialize");

    expect(screen.queryByText(/read-only/i)).toBeNull();
    await waitFor(() => expect(path()).toBe("/loop-editor/a-id"));
  });

  test("navigating to the loop whose old version is shown opens its latest", async () => {
    setup([loopA]);
    await openLoop("Loop A", "Initialize");
    chooseFromLoopMenu("Loop A", "Versions");
    fireEvent.click(await screen.findByText("v1", { selector: ".version-number" }));
    await screen.findByText(/read-only/i);

    await act(async () => go("/loop-editor/a-id"));

    await waitFor(() => expect(screen.queryByText(/read-only/i)).toBeNull());
    expect(nodeShown("Initialize")).toBe(true);
  });

  test.each([
    [
      "node dialog",
      () => fireEvent.click(within(screen.getByTestId("react-flow")).getByText("Initialize")),
      () => screen.queryByRole("button", { name: "Delete Node" }),
    ],
    [
      "selected connection",
      () => fireEvent.click(screen.getByTestId("pick-edge")),
      () => screen.queryByText("Delete Edge"),
    ],
  ])("another loop opens without the %s of the last one", async (_, select, shown) => {
    setup([loopA, loopB]);
    await openLoop("Loop A", "Initialize");
    select();
    await waitFor(() => expect(shown()).not.toBeNull());

    await openLoop("Loop B", "B Start");

    expect(shown()).toBeNull();
  });
});
