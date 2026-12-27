import { describe, expect, test, vi, afterEach } from "vite-plus/test";
import { render, screen, fireEvent, cleanup, within } from "@testing-library/react";
import FeedbackActions from "./FeedbackActions";
import { PR_MERGE, destinationOf } from "../utils/nodeOutputs";
import { EdgeType, NodeType } from "../types";
import ImageLightbox from "./ImageLightbox";

afterEach(cleanup);

describe("FeedbackActions", () => {
  test("renders one button per connected custom edge name", () => {
    render(
      <FeedbackActions
        actions="OnSuccess,Respond,Escalate,OnFailure"
        onApprove={vi.fn()}
        onReject={vi.fn()}
        onEdge={vi.fn()}
      />,
    );

    expect(screen.getByText("Approve")).toBeTruthy();
    expect(screen.getByText("Reject")).toBeTruthy();
    expect(screen.getByText("Respond")).toBeTruthy();
    expect(screen.getByText("Escalate")).toBeTruthy();
  });

  test("clicking a custom edge button calls onEdge with that edge name", () => {
    const onEdge = vi.fn();
    render(
      <FeedbackActions
        actions="OnSuccess,Escalate,OnFailure"
        onApprove={vi.fn()}
        onReject={vi.fn()}
        onEdge={onEdge}
      />,
    );

    fireEvent.click(screen.getByText("Escalate"));
    expect(onEdge).toHaveBeenCalledWith("Escalate");
  });

  test("defaults to Approve + Reject with no custom buttons when actions are empty", () => {
    render(
      <FeedbackActions actions={null} onApprove={vi.fn()} onReject={vi.fn()} onEdge={vi.fn()} />,
    );

    expect(screen.getByText("Approve")).toBeTruthy();
    expect(screen.getByText("Reject")).toBeTruthy();
    // No custom edge tokens => only the two role buttons render.
    expect(screen.getAllByRole("button")).toHaveLength(2);
  });

  test("no Merge button when onMerge is not provided", () => {
    render(
      <FeedbackActions actions={null} onApprove={vi.fn()} onReject={vi.fn()} onEdge={vi.fn()} />,
    );
    expect(screen.queryByText("Merge")).toBeNull();
  });

  test("confirming Merge calls onMerge with delete-branch checked by default", () => {
    const onMerge = vi.fn();
    render(
      <FeedbackActions
        actions="OnSuccess,OnFailure"
        onApprove={vi.fn()}
        onReject={vi.fn()}
        onEdge={vi.fn()}
        onMerge={onMerge}
      />,
    );

    // The confirmation popup is only shown after clicking Merge.
    expect(screen.queryByText("Delete branch after merge")).toBeNull();
    fireEvent.click(screen.getByText("Merge"));

    const checkbox = screen.getByRole("checkbox") as HTMLInputElement;
    expect(checkbox.checked).toBe(true);

    fireEvent.click(screen.getByText("Confirm Merge"));
    expect(onMerge).toHaveBeenCalledWith(true);
  });

  test("unchecking the box merges without deleting the branch", () => {
    const onMerge = vi.fn();
    render(
      <FeedbackActions
        actions="OnSuccess,OnFailure"
        onApprove={vi.fn()}
        onReject={vi.fn()}
        onEdge={vi.fn()}
        onMerge={onMerge}
      />,
    );

    fireEvent.click(screen.getByText("Merge"));
    fireEvent.click(screen.getByRole("checkbox"));
    fireEvent.click(screen.getByText("Confirm Merge"));
    expect(onMerge).toHaveBeenCalledWith(false);
  });

  test("cancelling the Merge confirmation does not call onMerge", () => {
    const onMerge = vi.fn();
    render(
      <FeedbackActions
        actions="OnSuccess,OnFailure"
        onApprove={vi.fn()}
        onReject={vi.fn()}
        onEdge={vi.fn()}
        onMerge={onMerge}
      />,
    );

    fireEvent.click(screen.getByText("Merge"));
    fireEvent.click(screen.getByText("Cancel"));
    expect(onMerge).not.toHaveBeenCalled();
    expect(screen.queryByText("Delete branch after merge")).toBeNull();
  });

  const hiding =
    (...hidden: string[]) =>
    (name: string) =>
      !hidden.includes(name);

  const buttonNames = () => screen.queryAllByRole("button").map((b) => b.textContent);

  test("a visible output beside hidden ones still submits as before", () => {
    const onEdge = vi.fn();
    const onReject = vi.fn();
    render(
      <FeedbackActions
        actions="OnSuccess,Respond,Escalate,OnFailure"
        onApprove={vi.fn()}
        onReject={onReject}
        onEdge={onEdge}
        isVisible={hiding("OnSuccess", "Escalate")}
      />,
    );

    expect(screen.queryByText("Approve")).toBeNull();
    expect(screen.queryByText("Escalate")).toBeNull();
    fireEvent.click(screen.getByText("Respond"));
    fireEvent.click(screen.getByText("Reject"));
    expect(onEdge).toHaveBeenCalledWith("Respond");
    expect(onReject).toHaveBeenCalledTimes(1);
  });

  test("Merge and its confirmation work with every output hidden", () => {
    const onMerge = vi.fn();
    render(
      <FeedbackActions
        actions="OnSuccess,OnFailure,on_merged"
        onApprove={vi.fn()}
        onReject={vi.fn()}
        onEdge={vi.fn()}
        onMerge={onMerge}
        isVisible={() => false}
      />,
    );

    expect(buttonNames()).toEqual(["Merge"]);
    fireEvent.click(screen.getByText("Merge"));
    expect((screen.getByRole("checkbox") as HTMLInputElement).checked).toBe(true);
    fireEvent.click(screen.getByText("Confirm Merge"));
    expect(onMerge).toHaveBeenCalledWith(true);
  });

  test.each([
    ["Approve", "OnSuccess", "onApprove"],
    ["Reject", "OnFailure", "onReject"],
    ["Escalate", "Escalate", "onEdge"],
  ] as const)(
    "%s on an output that asks to confirm sends nothing until confirmed",
    (label, output, handler) => {
      const handlers = { onApprove: vi.fn(), onReject: vi.fn(), onEdge: vi.fn() };
      render(
        <FeedbackActions
          actions="OnSuccess,Escalate,OnFailure"
          {...handlers}
          needsConfirm={(name) => name === output}
        />,
      );

      const pressed = screen.getByRole("button", { name: label });
      fireEvent.click(pressed);
      const dialog = screen.getByRole("dialog", { name: `Confirm ${label}` });
      expect(dialog.textContent).toContain(`${label}?`);
      // It takes the place of the buttons rather than opening over them: the
      // confirm button and Cancel are all there is.
      expect(screen.getAllByRole("button").map((b) => b.textContent)).toEqual([label, "Cancel"]);
      for (const called of Object.values(handlers)) expect(called).not.toHaveBeenCalled();

      fireEvent.click(within(dialog).getByRole("button", { name: label }));
      expect(screen.queryByRole("dialog")).toBeNull();
      expect(handlers[handler]).toHaveBeenCalledTimes(1);
      if (handler === "onEdge") expect(handlers.onEdge).toHaveBeenCalledWith("Escalate");
      for (const [name, called] of Object.entries(handlers)) {
        if (name !== handler) expect(called).not.toHaveBeenCalled();
      }
    },
  );

  test("cancelling the confirmation sends nothing", () => {
    const onEdge = vi.fn();
    render(
      <FeedbackActions
        actions="OnSuccess,Escalate,OnFailure"
        onApprove={vi.fn()}
        onReject={vi.fn()}
        onEdge={onEdge}
        needsConfirm={(name) => name === "Escalate"}
      />,
    );

    fireEvent.click(screen.getByRole("button", { name: "Escalate" }));
    fireEvent.click(screen.getByRole("button", { name: "Cancel" }));

    expect(screen.queryByRole("dialog")).toBeNull();
    expect(onEdge).not.toHaveBeenCalled();
  });

  test("outputs that do not ask to confirm send at once", () => {
    const onApprove = vi.fn();
    const onEdge = vi.fn();
    render(
      <FeedbackActions
        actions="OnSuccess,Escalate,OnFailure"
        onApprove={onApprove}
        onReject={vi.fn()}
        onEdge={onEdge}
        needsConfirm={(name) => name === "OnFailure"}
      />,
    );

    fireEvent.click(screen.getByText("Approve"));
    fireEvent.click(screen.getByText("Escalate"));

    expect(screen.queryByRole("dialog")).toBeNull();
    expect(onApprove).toHaveBeenCalledTimes(1);
    expect(onEdge).toHaveBeenCalledWith("Escalate");
  });

  test("a confirmation stays while the same question is read anew, and drops on another", () => {
    const sent: string[] = [];
    const actions = (question: string, busy = false) => (
      <FeedbackActions
        actions="OnSuccess,Escalate,OnFailure"
        onApprove={vi.fn()}
        onReject={vi.fn()}
        onEdge={() => sent.push(question)}
        needsConfirm={(name) => name === "Escalate"}
        question={question}
        busy={busy}
      />
    );
    const { rerender } = render(actions("run|1"));
    fireEvent.click(screen.getByRole("button", { name: "Escalate" }));
    const confirm = screen.getByRole<HTMLButtonElement>("button", { name: "Escalate" });

    rerender(actions("run|1", true));
    fireEvent.click(confirm);
    expect(screen.getByRole("dialog", { name: "Confirm Escalate" })).toBeTruthy();
    expect(confirm.getAttribute("aria-disabled")).toBe("true");
    expect(document.activeElement).toBe(confirm);
    expect(sent).toEqual([]);

    rerender(actions("run|2"));
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(sent).toEqual([]);
  });

  test("Merge and its confirmation send nothing while busy", () => {
    const onMerge = vi.fn();
    const actions = (busy: boolean) => (
      <FeedbackActions
        actions=""
        onApprove={vi.fn()}
        onReject={vi.fn()}
        onEdge={vi.fn()}
        onMerge={onMerge}
        busy={busy}
      />
    );
    const { rerender } = render(actions(false));
    fireEvent.click(screen.getByRole("button", { name: "Merge" }));

    rerender(actions(true));
    fireEvent.click(screen.getByRole("button", { name: "Confirm Merge" }));

    expect(screen.getByRole<HTMLButtonElement>("button", { name: "Merge" }).disabled).toBe(true);
    expect(onMerge).not.toHaveBeenCalled();
  });
});

const PURPLE = "#7e22ce";

describe("FeedbackActions — button look", () => {
  test("the tone class and the output colour reach the buttons and the confirm button", () => {
    render(
      <FeedbackActions
        actions="OnSuccess,Escalate,OnFailure"
        onApprove={vi.fn()}
        onReject={vi.fn()}
        onEdge={vi.fn()}
        onMerge={vi.fn()}
        needsConfirm={(name) => name === "Escalate"}
        colorOf={(name) => (name === "Escalate" ? PURPLE : null)}
      />,
    );

    expect(screen.getByRole("button", { name: "Merge" }).classList.contains("btn-primary")).toBe(
      true,
    );
    expect(screen.getByRole("button", { name: "Reject" }).classList.contains("btn-danger")).toBe(
      true,
    );
    const escalate = screen.getByRole("button", { name: "Escalate" });
    expect(escalate.style.getPropertyValue("--output-color")).toBe(PURPLE);
    expectColourMarker(escalate, true);
    const approve = screen.getByRole("button", { name: "Approve" });
    expect(approve.getAttribute("style")).toBeNull();
    expectColourMarker(approve, false);

    fireEvent.click(escalate);
    const dialog = screen.getByRole("dialog", { name: "Confirm Escalate" });
    const confirm = within(dialog).getByRole("button", { name: "Escalate" });
    expect(confirm.style.getPropertyValue("--output-color")).toBe(PURPLE);
    expectColourMarker(confirm, true);
    expect(confirm.classList.contains("btn-primary")).toBe(true);
  });

  test("the confirm button of an uncoloured Reject is a danger button without a colour marker", () => {
    render(
      <FeedbackActions
        actions="OnSuccess,OnFailure"
        onApprove={vi.fn()}
        onReject={vi.fn()}
        onEdge={vi.fn()}
        needsConfirm={(name) => name === "OnFailure"}
      />,
    );

    fireEvent.click(screen.getByRole("button", { name: "Reject" }));
    const confirm = within(screen.getByRole("dialog", { name: "Confirm Reject" })).getByRole(
      "button",
      { name: "Reject" },
    );
    expect(confirm.classList.contains("btn-danger")).toBe(true);
    expectColourMarker(confirm, false);
  });
});

/** The class and the dot that mark a button carrying its output's colour. */
function expectColourMarker(button: HTMLElement, marked: boolean) {
  expect(button.classList.contains("has-output-color")).toBe(marked);
  expect(button.querySelector(".output-color-dot") !== null).toBe(marked);
}

describe("FeedbackActions — Enter in the feedback box", () => {
  type Props = Parameters<typeof FeedbackActions>[0];

  function renderBox(props: Partial<Props> = {}) {
    const handlers = { onApprove: vi.fn(), onReject: vi.fn(), onEdge: vi.fn() };
    render(
      <FeedbackActions
        actions="OnSuccess,Escalate,OnFailure"
        {...handlers}
        input={{ value: "Ship it", onChange: vi.fn(), placeholder: "Optional input...", rows: 3 }}
        defaultOutput="OnSuccess"
        submitDefaultOnEnter
        {...props}
      />,
    );
    const sent = () =>
      Object.values(handlers).reduce((count, handler) => count + handler.mock.calls.length, 0);
    return { handlers, sent, box: screen.getByRole("textbox") };
  }

  /** Presses Enter on `el`; true when the press was left to its default, a new line in a text box. */
  const enter = (el: HTMLElement, init: Record<string, unknown> = {}) =>
    fireEvent.keyDown(el, { key: "Enter", code: "Enter", ...init });

  /** The output button whose text, ignoring any ⏎ marker, is `label`. */
  const outputButton = (label: string) => {
    const found = screen
      .getAllByRole("button")
      .filter((button) => (button.textContent ?? "").replace(/⏎/g, "").trim() === label);
    expect(found, label).toHaveLength(1);
    return found[0];
  };

  test.each([
    ["OnSuccess", "onApprove"],
    ["OnFailure", "onReject"],
    ["Escalate", "onEdge"],
  ] as const)(
    "Enter takes the default output %s, as its button would, and types no new line",
    (output, handler) => {
      const { box, handlers } = renderBox({ defaultOutput: output });

      expect(enter(box)).toBe(false);

      expect(handlers[handler]).toHaveBeenCalledTimes(1);
      if (handler === "onEdge") expect(handlers.onEdge).toHaveBeenCalledWith("Escalate");
      for (const [name, called] of Object.entries(handlers)) {
        if (name !== handler) expect(called).not.toHaveBeenCalled();
      }
    },
  );

  test.each<[string, Partial<Props>, Record<string, unknown>]>([
    ["Shift+Enter", {}, { shiftKey: true }],
    ["Enter while an IME is composing", {}, { isComposing: true }],
    ["a held-down Enter", {}, { repeat: true }],
    ["Enter while an answer is being sent", { busy: true }, {}],
    ["Enter with the preference off", { submitDefaultOnEnter: false }, {}],
    ["Enter on a node with no default", { defaultOutput: null }, {}],
    ["Enter when the default is hidden", { isVisible: (name: string) => name !== "OnSuccess" }, {}],
    ["Enter when the default has no edge", { defaultOutput: "Later" }, {}],
    ["Enter when every output is hidden", { isVisible: () => false }, {}],
    ["Enter when Merge is named the default", { defaultOutput: "Merge", onMerge: vi.fn() }, {}],
  ])("%s types a new line and sends nothing", (_, props, init) => {
    const { box, sent } = renderBox(props);

    expect(enter(box, init)).toBe(true);

    expect(sent()).toBe(0);
    expect(screen.queryByRole("dialog")).toBeNull();
    if (props.onMerge) expect(props.onMerge).not.toHaveBeenCalled();
  });

  test("the Enter that commits an IME composition after it has ended, as Safari sends it, sends nothing", () => {
    const { box, sent } = renderBox();

    expect(enter(box, { isComposing: false, keyCode: 229 })).toBe(true);

    expect(sent()).toBe(0);
    expect(screen.queryByRole("dialog")).toBeNull();
  });

  test("with the preference on, the default output's button alone shows ⏎", () => {
    renderBox({ defaultOutput: "Escalate" });

    expect(outputButton("Escalate").textContent).toContain("⏎");
    expect(outputButton("Approve").textContent).not.toContain("⏎");
    expect(outputButton("Reject").textContent).not.toContain("⏎");
  });

  test.each<[string, Partial<Props>]>([
    ["the preference is off", { submitDefaultOnEnter: false }],
    ["the node has no default", { defaultOutput: null }],
    ["the default is hidden", { isVisible: (name: string) => name !== "OnSuccess" }],
  ])("no button shows ⏎ when %s", (_, props) => {
    renderBox(props);

    expect(document.body.textContent).not.toContain("⏎");
  });

  test("Enter on a default that asks to confirm opens the dialog with its confirm button focused, and a second Enter confirms it once", () => {
    const { box, handlers, sent } = renderBox({
      defaultOutput: "Escalate",
      needsConfirm: (name) => name === "Escalate",
    });

    expect(enter(box)).toBe(false);
    const dialog = screen.getByRole("dialog", { name: "Confirm Escalate" });
    const confirm = within(dialog).getByRole("button", { name: "Escalate" });
    expect(sent()).toBe(0);
    expect(document.activeElement).toBe(confirm);

    enter(confirm);

    expect(screen.queryByRole("dialog")).toBeNull();
    expect(handlers.onEdge).toHaveBeenCalledTimes(1);
    expect(handlers.onEdge).toHaveBeenCalledWith("Escalate");
    expect(sent()).toBe(1);
    expect(document.activeElement).toBe(box);
  });

  test("a held-down Enter on the focused confirm button does not confirm", () => {
    const { box, handlers, sent } = renderBox({
      needsConfirm: (name) => name === "OnSuccess",
    });

    enter(box);
    const confirm = within(screen.getByRole("dialog", { name: "Confirm Approve" })).getByRole(
      "button",
      { name: "Approve" },
    );
    enter(confirm, { repeat: true });

    expect(screen.getByRole("dialog", { name: "Confirm Approve" })).toBeTruthy();
    expect(sent()).toBe(0);

    enter(confirm);
    expect(handlers.onApprove).toHaveBeenCalledTimes(1);
    expect(sent()).toBe(1);
  });

  test("Escape on the confirm dialog cancels it, sends nothing and gives focus back to the box", () => {
    const { box, sent } = renderBox({
      defaultOutput: "Escalate",
      needsConfirm: (name) => name === "Escalate",
    });

    enter(box);
    const confirm = within(screen.getByRole("dialog", { name: "Confirm Escalate" })).getByRole(
      "button",
      { name: "Escalate" },
    );
    fireEvent.keyDown(confirm, { key: "Escape", code: "Escape" });

    expect(screen.queryByRole("dialog")).toBeNull();
    expect(sent()).toBe(0);
    expect(document.activeElement).toBe(box);
  });

  test.each([true, false])(
    "clicking an output that asks to confirm focuses the confirm button, with the preference %s, and Cancel gives focus back to the box",
    (preference) => {
      const { box, sent } = renderBox({
        submitDefaultOnEnter: preference,
        needsConfirm: (name) => name === "OnFailure",
      });

      fireEvent.click(outputButton("Reject"));
      const dialog = screen.getByRole("dialog", { name: "Confirm Reject" });
      expect(document.activeElement).toBe(within(dialog).getByRole("button", { name: "Reject" }));

      fireEvent.click(within(dialog).getByRole("button", { name: "Cancel" }));
      expect(screen.queryByRole("dialog")).toBeNull();
      expect(sent()).toBe(0);
      expect(document.activeElement).toBe(box);
    },
  );
});

describe("FeedbackActions — order", () => {
  const names = () =>
    screen.getAllByRole("button").map((b) => (b.textContent ?? "").replace(/⏎/g, "").trim());
  test("the default output comes first, and Reject comes last", () => {
    render(
      <FeedbackActions
        actions="OnSuccess,Revise,Split,OnFailure"
        onApprove={vi.fn()}
        onReject={vi.fn()}
        onEdge={vi.fn()}
        defaultOutput="Split"
      />,
    );

    expect(names()).toEqual(["Split", "Approve", "Revise", "Reject"]);
  });

  test("an output that asks to confirm shows its label as it is, with nothing added that reads as cut off", () => {
    render(
      <FeedbackActions
        actions="OnSuccess,Park,OnFailure"
        onApprove={vi.fn()}
        onReject={vi.fn()}
        onEdge={vi.fn()}
        needsConfirm={(name) => name === "Park"}
      />,
    );

    expect(screen.getByRole("button", { name: "Park" }).textContent).toBe("Park");
  });

  test("an output called Merge is its own answer, apart from the PR merge", () => {
    const onEdge = vi.fn();
    const onMerge = vi.fn();
    render(
      <FeedbackActions
        actions="OnSuccess,Merge,OnFailure"
        onApprove={vi.fn()}
        onReject={vi.fn()}
        onEdge={onEdge}
        onMerge={onMerge}
      />,
    );

    const merges = screen.getAllByRole("button", { name: "Merge" });
    expect(merges).toHaveLength(2);
    const output = merges[1];
    fireEvent.click(output);
    expect(onEdge).toHaveBeenCalledWith("Merge");
    expect(onMerge).not.toHaveBeenCalled();
  });
});

describe("FeedbackActions destinations and keys", () => {
  const destinations: Record<string, string> = {
    [PR_MERGE]: "→ Cleanup",
    OnSuccess: "→ Develop",
    "Needs Work": "→ Plan",
  };
  const stubDestinationOf = (name: string) => destinations[name] ?? "→ run stops";

  test("each button says where the run goes, with the output name as written", () => {
    render(
      <FeedbackActions
        actions="OnSuccess,Needs Work,OnFailure"
        onApprove={vi.fn()}
        onReject={vi.fn()}
        onEdge={vi.fn()}
        onMerge={vi.fn()}
        destinationOf={stubDestinationOf}
      />,
    );

    expect(screen.getByRole("button", { name: /^Approve/ }).textContent).toContain("→ Develop");
    expect(screen.getByRole("button", { name: /^Needs Work/ }).textContent).toContain("→ Plan");
    expect(screen.getByRole("button", { name: /^Reject/ }).textContent).toContain("→ run stops");
    expect(screen.getByRole("button", { name: /^Merge/ }).textContent).toContain("→ Cleanup");
  });

  test.each([
    ["only on_merged is wired", ["on_merged"], "→ on_merged step"],
    ["on_merged and OnSuccess are both wired", ["OnSuccess", "on_merged"], "→ on_merged step"],
    ["only OnSuccess is wired", ["OnSuccess"], "→ OnSuccess step"],
    ["neither is wired", [], "→ run stops"],
  ])("Merge says where a merge leads when %s", (_, wired, expected) => {
    const graph = {
      nodes: wired.map((name) => ({
        id: name,
        label: `${name} step`,
        type: NodeType.AI,
        config: {},
      })),
      edges: wired.map((name) => ({
        id: name,
        sourceNodeId: "pr",
        targetNodeId: name,
        ...(name === "OnSuccess"
          ? { edgeType: EdgeType.OnSuccess }
          : { edgeType: EdgeType.Custom, name }),
      })),
    };
    render(
      <FeedbackActions
        actions="OnSuccess,OnFailure"
        onApprove={vi.fn()}
        onReject={vi.fn()}
        onEdge={vi.fn()}
        onMerge={vi.fn()}
        destinationOf={destinationOf(graph, "pr")}
      />,
    );

    expect(screen.getByRole("button", { name: /^Merge/ }).textContent).toBe(`Merge${expected}`);
  });

  test("a digit presses the button of that number, and a confirmation still applies", () => {
    const onApprove = vi.fn();
    const onEdge = vi.fn();
    render(
      <FeedbackActions
        actions="OnSuccess,Needs Work,OnFailure"
        onApprove={onApprove}
        onReject={vi.fn()}
        onEdge={onEdge}
        needsConfirm={(name) => name === "Needs Work"}
        shortcuts
      />,
    );

    fireEvent.keyDown(window, { key: "1" });
    expect(onApprove).toHaveBeenCalledTimes(1);

    fireEvent.keyDown(window, { key: "2" });
    expect(onEdge).not.toHaveBeenCalled();
    fireEvent.click(within(screen.getByRole("dialog")).getByRole("button", { name: "Needs Work" }));
    expect(onEdge).toHaveBeenCalledWith("Needs Work");
  });

  test("digits are ignored while typing, and without shortcuts", () => {
    const onApprove = vi.fn();
    const props = {
      actions: "OnSuccess,OnFailure",
      onApprove,
      onReject: vi.fn(),
      onEdge: vi.fn(),
    };
    const { rerender } = render(
      <FeedbackActions
        {...props}
        shortcuts
        input={{ value: "", onChange: vi.fn(), placeholder: "Say", rows: 2 }}
      />,
    );

    fireEvent.keyDown(screen.getByPlaceholderText("Say"), { key: "1" });
    expect(onApprove).not.toHaveBeenCalled();

    rerender(<FeedbackActions {...props} />);
    fireEvent.keyDown(window, { key: "1" });
    expect(onApprove).not.toHaveBeenCalled();
  });

  test("a digit does nothing while the merge confirmation is open", () => {
    const onReject = vi.fn();
    render(
      <FeedbackActions
        actions="OnSuccess,OnFailure"
        onApprove={vi.fn()}
        onReject={onReject}
        onEdge={vi.fn()}
        onMerge={vi.fn()}
        shortcuts
      />,
    );

    fireEvent.keyDown(window, { key: "2" });
    expect(screen.getByRole("dialog", { name: "Confirm merge" })).toBeTruthy();
    fireEvent.keyDown(window, { key: "3" });
    expect(onReject).not.toHaveBeenCalled();
  });

  test("a digit does nothing while an image preview is open over the answers", () => {
    const onApprove = vi.fn();
    const answers = (
      <FeedbackActions
        actions="OnSuccess,OnFailure"
        onApprove={onApprove}
        onReject={vi.fn()}
        onEdge={vi.fn()}
        shortcuts
      />
    );
    const { rerender } = render(
      <>
        {answers}
        <ImageLightbox url="blob:shot" alt="Shot" onClose={vi.fn()} />
      </>,
    );

    fireEvent.keyDown(window, { key: "1" });
    expect(onApprove).not.toHaveBeenCalled();

    rerender(<>{answers}</>);
    fireEvent.keyDown(window, { key: "1" });
    expect(onApprove).toHaveBeenCalledTimes(1);
  });

  test("digits answer from inside the modal dialog the buttons are part of", () => {
    const onApprove = vi.fn();
    render(
      <div role="dialog" aria-modal="true" aria-label="Work item">
        <FeedbackActions
          actions="OnSuccess,OnFailure"
          onApprove={onApprove}
          onReject={vi.fn()}
          onEdge={vi.fn()}
          shortcuts
        />
      </div>,
    );

    fireEvent.keyDown(screen.getByRole("button", { name: "Approve" }), { key: "1" });
    expect(onApprove).toHaveBeenCalledTimes(1);
  });
});
