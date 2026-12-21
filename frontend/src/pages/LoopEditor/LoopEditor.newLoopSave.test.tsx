import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { render, screen, waitFor, fireEvent, cleanup, within } from "@testing-library/react";
import { MemoryRouter, Routes, Route, useLocation } from "react-router";
import { AuthContext } from "../../hooks/useAuth";
import { NodeType, EdgeType } from "../../types";
import LoopEditor from "./index";
import { WorkItemHubProvider } from "../../hooks/useWorkItemHub";

const mockMounts = vi.fn();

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
    Panel: ({ children }: any) => React.createElement("div", null, children),
  };
});

vi.mock("../../components/LoopHighlightLayer", () => ({
  LoopHighlightProvider: ({ children }: any) => children,
  LoopHighlightLayer: () => null,
}));

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  mockMounts.mockClear();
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

function setup(initial: Array<ReturnType<typeof makeLoop>>) {
  const stored = [...initial];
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
    if (method === "POST" && urlStr.includes("/validate")) return ok({ valid: true, errors: [] });
    if (method === "POST" && urlStr.includes("/clone")) {
      stored.push(makeLoop("clone-id", "My Clone"));
      return ok({ id: "clone-id" });
    }
    if (method === "POST" && urlStr.endsWith("/looptemplates")) {
      stored.push({ ...makeLoop(NEW_ID, body.name), nodes: body.nodes, edges: body.edges });
      return ok({ id: NEW_ID });
    }
    if (method === "PUT" && urlStr.includes("/looptemplates/")) {
      return ok({ id: urlStr.split("/").pop(), version: 2, requestApplied: false });
    }
    if (method === "GET" && urlStr.includes("/looptemplates") && !urlStr.includes("versions"))
      return ok(stored);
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
      await waitFor(() =>
        expect(within(screen.getByTestId("react-flow")).getByText(type)).toBeTruthy(),
      );
      await new Promise((r) => setTimeout(r, 5));
    }
    fireEvent.click(screen.getByTestId("link-nodes"));
    fireEvent.click(await screen.findByText("Connect"));
    const mountsBefore = mockMounts.mock.calls.length;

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
    expect(within(screen.getByTestId("react-flow")).getByText(NodeType.Start)).toBeTruthy();
    // The canvas was not remounted, so the viewport is untouched.
    expect(mockMounts.mock.calls.length).toBe(mountsBefore);

    // Still open after the "Saved!" timer would have run.
    await new Promise((r) => setTimeout(r, 3200));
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
  }, 15000);
});

describe("Loop Editor save after clone", () => {
  test("a cloned loop opened and saved updates the clone and stays open", async () => {
    const calls = setup([makeLoop("orig-id", "Original")]);
    await waitFor(() => expect(screen.getByText("Original")).toBeTruthy());
    fireEvent.click(screen.getByText("Clone"));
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
  }, 15000);
});
