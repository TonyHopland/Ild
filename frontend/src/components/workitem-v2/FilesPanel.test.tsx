import { StrictMode } from "react";
import { afterEach, beforeEach, describe, expect, test, vi } from "vite-plus/test";
import { render, screen, fireEvent, cleanup, act, within } from "@testing-library/react";
import FilesPanel, { FILES_REFRESH_DEBOUNCE_MS, workItemKey } from "./FilesPanel";
import {
  WorkItem,
  WorkItemStatus,
  WorktreeCommits,
  WorktreeDiffRange,
  WorktreeFileContent,
  WorktreeFileEntry,
  WorktreeFiles,
} from "../../types";
import * as authServices from "../../services/auth";
import * as saveBlobModule from "../../utils/saveBlob";
import { rerenderThroughDebounce, settle, withFakeDebounceClock } from "../../test-support";

// Every panel asks for the commit list it offers ranges from; one with no
// commits of its own leaves the rest of the panel exactly as it was.
beforeEach(() => {
  vi.spyOn(authServices.workItemService, "getFileCommits").mockResolvedValue({
    baseSha: "ba5e".repeat(10),
    commits: [],
  });
});

afterEach(() => {
  vi.useRealTimers();
  cleanup();
  vi.restoreAllMocks();
});

/** The panel as the dialog renders it: a fresh instance per item and worktree. */
function panelFor(workItem: WorkItem) {
  return <FilesPanel key={workItemKey(workItem)} workItem={workItem} />;
}

function makeWorkItem(overrides: Partial<WorkItem> = {}): WorkItem {
  return {
    id: "wi-1",
    title: "Test",
    description: "",
    status: WorkItemStatus.Running,
    priority: 0,
    tags: [],
    loopTemplateId: "tmpl-1",
    loopTemplateVersion: "v1",
    repositoryId: "repo-1",
    prUrl: null,
    pullRequestBranch: null,
    humanFeedbackReason: null,
    humanFeedbackActions: null,
    createdAt: "2025-01-01T00:00:00Z",
    startedAt: null,
    completedAt: null,
    currentLoopRunId: null,
    dependencyIds: [],
    worktreePath: "/tmp/wt",
    branchName: "ild/wi-1",
    ...overrides,
  };
}

async function renderPanel(workItem: WorkItem) {
  await act(async () => {
    render(<FilesPanel workItem={workItem} />);
    await Promise.resolve();
  });
}

describe("FilesPanel", () => {
  test("shows the file tree and filters to changes in PR mode", async () => {
    vi.spyOn(authServices.workItemService, "getFiles").mockResolvedValue({
      worktreePath: "/tmp/wt",
      files: [
        { path: "src/changed.ts", changeStatus: "modified" },
        { path: "src/untouched.ts", changeStatus: "none" },
      ],
    });

    await renderPanel(makeWorkItem());

    // Folders start collapsed — open src to reveal its files.
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: /src/ }));
      await Promise.resolve();
    });

    expect(screen.getByText("changed.ts")).toBeTruthy();
    expect(screen.getByText("untouched.ts")).toBeTruthy();

    // Switching to "Changes" hides files with no diff from the base branch.
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: /Changes \(1\)/ }));
      await Promise.resolve();
    });

    expect(screen.getByText("changed.ts")).toBeTruthy();
    expect(screen.queryByText("untouched.ts")).toBeNull();
  });

  test("loads file content and toggles between code and diff views", async () => {
    vi.spyOn(authServices.workItemService, "getFiles").mockResolvedValue({
      worktreePath: "/tmp/wt",
      files: [{ path: "a.ts", changeStatus: "modified" }],
    });
    vi.spyOn(authServices.workItemService, "getFileContent").mockResolvedValue({
      path: "a.ts",
      changeStatus: "modified",
      content: "line1\nline2",
      diff: "@@ -1 +1 @@\n-old\n+line1",
      isBinary: false,
      imageMimeType: null,
      imageBase64: null,
    });

    await renderPanel(makeWorkItem());

    await act(async () => {
      fireEvent.click(screen.getByText("a.ts"));
      await Promise.resolve();
    });

    expect(authServices.workItemService.getFileContent).toHaveBeenCalledWith("wi-1", "a.ts");
    expect(screen.getByText("line1")).toBeTruthy();

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Diff" }));
      await Promise.resolve();
    });

    expect(screen.getByText("+line1")).toBeTruthy();
    expect(screen.getByText("-old")).toBeTruthy();
  });

  test("draws an inlined image, and keeps the diff view winning over it", async () => {
    vi.spyOn(authServices.workItemService, "getFiles").mockResolvedValue({
      worktreePath: "/tmp/wt",
      files: [{ path: "logo.png", changeStatus: "added" }],
    });
    vi.spyOn(authServices.workItemService, "getFileContent").mockResolvedValue({
      path: "logo.png",
      changeStatus: "added",
      content: null,
      diff: "Binary files differ",
      isBinary: true,
      imageMimeType: "image/png",
      imageBase64: "AAAB",
    });

    await renderPanel(makeWorkItem());
    await act(async () => {
      fireEvent.click(screen.getByText("logo.png"));
      await Promise.resolve();
    });

    const img = screen.getByAltText(/logo\.png/) as HTMLImageElement;
    expect(img.getAttribute("src")).toBe("data:image/png;base64,AAAB");
    expect(screen.queryByText(/Binary file/)).toBeNull();

    // Diff is still the ranking branch — the image doesn't intercept it.
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Diff" }));
      await Promise.resolve();
    });
    expect(screen.queryByAltText(/logo\.png/)).toBeNull();
    expect(screen.getByText("Binary files differ")).toBeTruthy();
  });

  test("still shows the fallback message for a binary the viewer can't draw", async () => {
    vi.spyOn(authServices.workItemService, "getFiles").mockResolvedValue({
      worktreePath: "/tmp/wt",
      files: [{ path: "blob.bin", changeStatus: "added" }],
    });
    vi.spyOn(authServices.workItemService, "getFileContent").mockResolvedValue({
      path: "blob.bin",
      changeStatus: "added",
      content: null,
      diff: null,
      isBinary: true,
      imageMimeType: null,
      imageBase64: null,
    });

    await renderPanel(makeWorkItem());
    await act(async () => {
      fireEvent.click(screen.getByText("blob.bin"));
      await Promise.resolve();
    });

    expect(screen.getByText(/Binary file/)).toBeTruthy();
    expect(document.querySelector(".wiv2-file-image")).toBeNull();
  });

  test("renders an empty state when there is no worktree", async () => {
    const getFiles = vi.spyOn(authServices.workItemService, "getFiles");
    await renderPanel(makeWorkItem({ worktreePath: null }));

    expect(screen.getByText(/No worktree/)).toBeTruthy();
    expect(getFiles).not.toHaveBeenCalled();
  });

  test("starts with every folder collapsed and expands on demand", async () => {
    vi.spyOn(authServices.workItemService, "getFiles").mockResolvedValue({
      worktreePath: "/tmp/wt",
      files: [{ path: "src/nested/deep.ts", changeStatus: "none" }],
    });

    await renderPanel(makeWorkItem());

    // The top-level folder shows, but its contents stay hidden until expanded.
    expect(screen.getByText("src")).toBeTruthy();
    expect(screen.queryByText("nested")).toBeNull();
    expect(screen.queryByText("deep.ts")).toBeNull();

    // Expanding reveals the next level — which is itself still collapsed.
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: /src/ }));
      await Promise.resolve();
    });
    expect(screen.getByText("nested")).toBeTruthy();
    expect(screen.queryByText("deep.ts")).toBeNull();
  });

  test("expands folders by default in the Changes view but stays collapsible", async () => {
    vi.spyOn(authServices.workItemService, "getFiles").mockResolvedValue({
      worktreePath: "/tmp/wt",
      files: [
        { path: "src/changed.ts", changeStatus: "modified" },
        { path: "src/untouched.ts", changeStatus: "none" },
      ],
    });

    await renderPanel(makeWorkItem());

    // The All-files view starts collapsed, so the file is hidden under src.
    expect(screen.queryByText("changed.ts")).toBeNull();

    // The Changes view starts expanded — changed files show without a click.
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: /Changes \(1\)/ }));
      await Promise.resolve();
    });
    expect(screen.getByText("changed.ts")).toBeTruthy();

    // It can still be collapsed from there.
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: /src/ }));
      await Promise.resolve();
    });
    expect(screen.queryByText("changed.ts")).toBeNull();
  });

  test("refreshes the file list and open file when the work item updates", async () => {
    const getFiles = vi.spyOn(authServices.workItemService, "getFiles").mockResolvedValue({
      worktreePath: "/tmp/wt",
      files: [{ path: "a.ts", changeStatus: "modified" }],
    });
    const getFileContent = vi
      .spyOn(authServices.workItemService, "getFileContent")
      .mockResolvedValue({
        path: "a.ts",
        changeStatus: "modified",
        content: "before",
        diff: null,
        isBinary: false,
        imageMimeType: null,
        imageBase64: null,
      });

    const workItem = makeWorkItem();
    let view!: ReturnType<typeof render>;
    await act(async () => {
      view = render(<FilesPanel workItem={workItem} />);
      await Promise.resolve();
    });

    await act(async () => {
      fireEvent.click(screen.getByText("a.ts"));
      await Promise.resolve();
    });
    expect(screen.getByText("before")).toBeTruthy();

    // The worktree changes underneath: a new file appears and a.ts is rewritten.
    getFiles.mockResolvedValue({
      worktreePath: "/tmp/wt",
      files: [
        { path: "a.ts", changeStatus: "modified" },
        { path: "b.ts", changeStatus: "added" },
      ],
    });
    getFileContent.mockResolvedValue({
      path: "a.ts",
      changeStatus: "modified",
      content: "after",
      diff: null,
      isBinary: false,
      imageMimeType: null,
      imageBase64: null,
    });

    // The parent refetches the work item and hands down a fresh object (same id).
    await rerenderThroughDebounce(
      view,
      FILES_REFRESH_DEBOUNCE_MS,
      <FilesPanel workItem={{ ...workItem, currentNodeLabel: "next-node" }} />,
    );

    expect(screen.getByText("b.ts")).toBeTruthy();
    expect(screen.getByText("after")).toBeTruthy();
    expect(screen.queryByText("before")).toBeNull();
  });

  describe("what makes the panel reload", () => {
    async function mountCounted() {
      const getFiles = vi.spyOn(authServices.workItemService, "getFiles").mockResolvedValue({
        worktreePath: "/tmp/wt",
        files: [{ path: "a.ts", changeStatus: "none" }],
      });
      const getFileCommits = vi.mocked(authServices.workItemService.getFileCommits);
      const workItem = makeWorkItem();
      let view!: ReturnType<typeof render>;
      await act(async () => {
        view = render(<FilesPanel workItem={workItem} />);
      });
      await settle(4);
      expect(getFiles).toHaveBeenCalledTimes(1);
      expect(getFileCommits).toHaveBeenCalledTimes(1);
      const handDown = (...items: WorkItem[]) =>
        rerenderThroughDebounce(
          view,
          FILES_REFRESH_DEBOUNCE_MS,
          ...items.map((item) => <FilesPanel workItem={item} />),
        );
      return { workItem, getFiles, getFileCommits, handDown };
    }

    test("a fresh object with the same run fields reloads nothing", async () => {
      const { workItem, getFiles, getFileCommits, handDown } = await mountCounted();
      await handDown({ ...workItem, title: "renamed" });
      expect(getFiles).toHaveBeenCalledTimes(1);
      expect(getFileCommits).toHaveBeenCalledTimes(1);
    });

    test("a status change reloads the files once for a burst, and reloads the commits once", async () => {
      const { workItem, getFiles, getFileCommits, handDown } = await mountCounted();
      await handDown(
        { ...workItem, status: WorkItemStatus.Done },
        { ...workItem, status: WorkItemStatus.HumanFeedback },
        { ...workItem, status: WorkItemStatus.Done },
      );
      expect(getFiles).toHaveBeenCalledTimes(2);
      expect(getFileCommits).toHaveBeenCalledTimes(2);
    });

    test("the run moving to another node reloads the files and the commits in the same status", async () => {
      const { workItem, getFiles, getFileCommits, handDown } = await mountCounted();
      await handDown({ ...workItem, currentNodeLabel: "Implement" });
      expect(getFiles).toHaveBeenCalledTimes(2);
      expect(getFileCommits).toHaveBeenCalledTimes(2);
      await handDown({ ...workItem, currentNodeLabel: "Review" });
      expect(getFiles).toHaveBeenCalledTimes(3);
      expect(getFileCommits).toHaveBeenCalledTimes(3);
    });

    test("React's dev double mount costs no extra reload", async () => {
      const getFiles = vi.spyOn(authServices.workItemService, "getFiles").mockResolvedValue({
        worktreePath: "/tmp/wt",
        files: [],
      });
      await withFakeDebounceClock(FILES_REFRESH_DEBOUNCE_MS, () => {
        render(
          <StrictMode>
            <FilesPanel workItem={makeWorkItem()} />
          </StrictMode>,
        );
      });
      expect(getFiles).toHaveBeenCalledTimes(1);
    });

    test("a new run reloads the commits as well", async () => {
      const { workItem, getFiles, getFileCommits, handDown } = await mountCounted();
      await handDown({ ...workItem, currentLoopRunId: "run-2" });
      expect(getFiles).toHaveBeenCalledTimes(2);
      expect(getFileCommits).toHaveBeenCalledTimes(2);
    });
  });

  test("keeps expanded folders open across a background refresh", async () => {
    const getFiles = vi.spyOn(authServices.workItemService, "getFiles").mockResolvedValue({
      worktreePath: "/tmp/wt",
      files: [{ path: "src/a.ts", changeStatus: "none" }],
    });

    const workItem = makeWorkItem();
    let view!: ReturnType<typeof render>;
    await act(async () => {
      view = render(<FilesPanel workItem={workItem} />);
      await Promise.resolve();
    });

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: /src/ }));
      await Promise.resolve();
    });
    expect(screen.getByText("a.ts")).toBeTruthy();

    // A background refresh brings in a new sibling file under the same folder.
    getFiles.mockResolvedValue({
      worktreePath: "/tmp/wt",
      files: [
        { path: "src/a.ts", changeStatus: "none" },
        { path: "src/b.ts", changeStatus: "added" },
      ],
    });

    await rerenderThroughDebounce(
      view,
      FILES_REFRESH_DEBOUNCE_MS,
      <FilesPanel workItem={{ ...workItem, currentNodeLabel: "next-node" }} />,
    );

    // The folder the user opened stays open and now lists both files.
    expect(screen.getByText("a.ts")).toBeTruthy();
    expect(screen.getByText("b.ts")).toBeTruthy();
  });
});

describe("FilesPanel markdown preview", () => {
  function mockFiles(paths: string[], content: string) {
    vi.spyOn(authServices.workItemService, "getFiles").mockResolvedValue({
      worktreePath: "/tmp/wt",
      files: paths.map((path) => ({ path, changeStatus: "modified" as const })),
    });
    vi.spyOn(authServices.workItemService, "getFileContent").mockImplementation(
      async (_id: string, path: string) => ({
        path,
        changeStatus: "modified" as const,
        content,
        diff: null,
        isBinary: false,
        imageMimeType: null,
        imageBase64: null,
      }),
    );
  }

  async function open(name: string) {
    await act(async () => {
      fireEvent.click(screen.getByText(name));
      await Promise.resolve();
    });
  }

  async function click(name: string) {
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name }));
      await Promise.resolve();
    });
  }

  test("offers Preview for markdown only, and renders the document when chosen", async () => {
    mockFiles(["notes.md", "a.ts"], "# Title\n\nbody text");
    await renderPanel(makeWorkItem());

    await open("notes.md");
    expect(screen.getByRole("button", { name: "Preview" })).toBeTruthy();
    // Code stays the default — a reviewer opening a file is reading changes,
    // not a rendered document.
    expect(document.querySelector(".wiv2-code")).toBeTruthy();
    expect(document.querySelector(".markdown-body")).toBeNull();

    await click("Preview");
    expect(screen.getByRole("heading", { name: "Title" })).toBeTruthy();
    expect(document.querySelector(".wiv2-code")).toBeNull();

    // A non-markdown file has no Preview to offer.
    await open("a.ts");
    expect(screen.queryByRole("button", { name: "Preview" })).toBeNull();
  });

  test("falls back to Code when a preview-mode selection lands on a non-markdown file", async () => {
    mockFiles(["notes.md", "a.ts"], "# Title");
    await renderPanel(makeWorkItem());

    await open("notes.md");
    await click("Preview");
    expect(document.querySelector(".markdown-body")).toBeTruthy();

    // Selecting a file with no preview must not strand the viewer: it shows the
    // code and marks Code as the active toggle.
    await open("a.ts");
    expect(document.querySelector(".markdown-body")).toBeNull();
    expect(document.querySelector(".wiv2-code")).toBeTruthy();
    expect(screen.getByRole("button", { name: "Code" }).getAttribute("aria-pressed")).toBe("true");

    // Going back to markdown restores the preview the user asked for.
    await open("notes.md");
    expect(document.querySelector(".markdown-body")).toBeTruthy();
  });

  test("previews an empty markdown file as an empty document, not as code", async () => {
    mockFiles(["empty.md"], "");
    await renderPanel(makeWorkItem());

    await open("empty.md");
    await click("Preview");

    // The toolbar says Preview, so the pane must not quietly show the code view.
    expect(screen.getByRole("button", { name: "Preview" }).getAttribute("aria-pressed")).toBe(
      "true",
    );
    expect(document.querySelector(".wiv2-file-markdown")).toBeTruthy();
    expect(document.querySelector(".wiv2-code")).toBeNull();
  });

  test("shows the binary notice for a markdown-suffixed binary rather than previewing it", async () => {
    vi.spyOn(authServices.workItemService, "getFiles").mockResolvedValue({
      worktreePath: "/tmp/wt",
      files: [{ path: "odd.md", changeStatus: "added" }],
    });
    vi.spyOn(authServices.workItemService, "getFileContent").mockResolvedValue({
      path: "odd.md",
      changeStatus: "added",
      // A markdown suffix over bytes the server could not hand back as text.
      content: "\u0000# not really markdown",
      diff: null,
      isBinary: true,
      imageMimeType: null,
      imageBase64: null,
    });

    await renderPanel(makeWorkItem());
    await open("odd.md");
    await click("Preview");

    expect(screen.getByText(/Binary file/)).toBeTruthy();
    expect(document.querySelector(".wiv2-file-markdown")).toBeNull();
  });

  test("keeps the Diff mode as the user clicks through files", async () => {
    vi.spyOn(authServices.workItemService, "getFiles").mockResolvedValue({
      worktreePath: "/tmp/wt",
      files: [
        { path: "a.ts", changeStatus: "modified" },
        { path: "b.ts", changeStatus: "modified" },
      ],
    });
    vi.spyOn(authServices.workItemService, "getFileContent").mockImplementation(
      async (_id: string, path: string) => ({
        path,
        changeStatus: "modified" as const,
        content: "unused",
        diff: `@@ -1 +1 @@\n+from ${path}`,
        isBinary: false,
        imageMimeType: null,
        imageBase64: null,
      }),
    );

    await renderPanel(makeWorkItem());
    await open("a.ts");
    await click("Diff");
    expect(screen.getByText("+from a.ts")).toBeTruthy();

    await open("b.ts");
    expect(screen.getByText("+from b.ts")).toBeTruthy();
  });
});

describe("FilesPanel syntax highlighting", () => {
  async function showCode(path: string, content: string) {
    vi.spyOn(authServices.workItemService, "getFiles").mockResolvedValue({
      worktreePath: "/tmp/wt",
      files: [{ path, changeStatus: "modified" }],
    });
    vi.spyOn(authServices.workItemService, "getFileContent").mockResolvedValue({
      path,
      changeStatus: "modified",
      content,
      diff: null,
      isBinary: false,
      imageMimeType: null,
      imageBase64: null,
    });

    await renderPanel(makeWorkItem());
    // Folders start collapsed, so walk down to the file one segment at a time.
    for (const segment of path.split("/")) {
      await act(async () => {
        fireEvent.click(screen.getByText(segment));
        await Promise.resolve();
      });
    }
    return Array.from(document.querySelectorAll(".wiv2-code-line"));
  }

  test("colours a file by the language its path implies", async () => {
    const [line] = await showCode("src/a.ts", "const answer = 42;");

    const classes = Array.from(line.querySelectorAll("span[class^='hljs']")).map((span) => [
      span.className,
      span.textContent,
    ]);
    expect(classes).toContainEqual(["hljs-keyword", "const"]);
    expect(classes).toContainEqual(["hljs-number", "42"]);
    // Splitting a line into spans must not change what it reads or copies as.
    expect(line.textContent).toBe("1const answer = 42;");
    expect(line.querySelector(".wiv2-code-gutter")?.textContent).toBe("1");
  });
});

/**
 * The rendering contract only — which rows the parse produces, and why, is
 * pinned directly in `utils/__tests__/unifiedDiff.test.ts`. What matters here is
 * that a segmented row survives the trip into the DOM intact: the marker outside
 * the spans, the raw patch text reproduced, and the class vocabulary the
 * stylesheet's two tiers key off.
 */
describe("FilesPanel diff rendering", () => {
  async function showDiff(diff: string) {
    vi.spyOn(authServices.workItemService, "getFiles").mockResolvedValue({
      worktreePath: "/tmp/wt",
      files: [{ path: "a.ts", changeStatus: "modified" }],
    });
    vi.spyOn(authServices.workItemService, "getFileContent").mockResolvedValue({
      path: "a.ts",
      changeStatus: "modified",
      content: "",
      diff,
      isBinary: false,
      imageMimeType: null,
      imageBase64: null,
    });

    await renderPanel(makeWorkItem());
    await act(async () => {
      fireEvent.click(screen.getByText("a.ts"));
      await Promise.resolve();
    });
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Diff" }));
      await Promise.resolve();
    });
    return Array.from(document.querySelectorAll(".wiv2-diff-line"));
  }

  /** The part of a row that holds the patch line itself, apart from its line numbers. */
  function textCell(row: Element) {
    const cell = row.querySelector(".wiv2-diff-text");
    expect(cell).not.toBeNull();
    return cell!;
  }

  /** A row's [original, current] line-number cells as shown, "" where blank. */
  function gutters(row: Element) {
    return Array.from(row.querySelectorAll(".wiv2-diff-gutter")).map((g) => g.textContent);
  }

  test("renders a paired line as its marker plus strongly shaded word spans", async () => {
    const [, del, add] = await showDiff(
      ["@@ -1 +1 @@", "-const timeout = 30;", "+const timeout = 60;"].join("\n"),
    );

    const strong = (row: Element) =>
      Array.from(row.querySelectorAll(".wiv2-diff-seg-add, .wiv2-diff-seg-del")).map(
        (seg) => seg.textContent,
      );
    expect(strong(del)).toEqual(["30"]);
    expect(strong(add)).toEqual(["60"]);

    // Splitting a line into spans must not change what it reads or copies as:
    // the marker stays outside them and the payload is reproduced in full.
    expect(textCell(del).textContent).toBe("-const timeout = 30;");
    expect(textCell(add).textContent).toBe("+const timeout = 60;");
    // The marker is a bare leading text node, not part of any segment span, so
    // it can never pick up the strong tier.
    for (const [row, marker] of [
      [del, "-"],
      [add, "+"],
    ] as const) {
      expect(textCell(row).firstChild?.nodeType).toBe(Node.TEXT_NODE);
      expect(textCell(row).firstChild?.textContent).toBe(marker);
    }
  });

  test("renders an unsegmented line as plain text in its shading class", async () => {
    // "hello" and "world" share nothing, so the pair keeps the light tier alone
    // and the row stays a single text node.
    const rows = await showDiff(["@@ -1 +1 @@", "-hello", "+world"].join("\n"));

    expect(document.querySelectorAll(".wiv2-diff-seg-add, .wiv2-diff-seg-del")).toHaveLength(0);
    expect(rows.map((row) => textCell(row).textContent)).toEqual([
      "@@ -1 +1 @@",
      "-hello",
      "+world",
    ]);
    expect(screen.getByText("-hello")).toBeTruthy();
    expect(screen.getByText("+world")).toBeTruthy();
  });

  test("shows original and current line numbers beside each line, blank where absent", async () => {
    const lines = [
      "diff --git a/a.ts b/a.ts",
      "--- a/a.ts",
      "+++ b/a.ts",
      "@@ -9,3 +9,3 @@ function f() {",
      " before",
      "-const timeout = 30;",
      "\\ No newline at end of file",
      "+const timeout = 60;",
      " after",
      "@@ -120,1 +120,2 @@",
      " kept",
      "+added",
    ];
    const rows = await showDiff(lines.join("\n"));

    // The preamble before the first hunk is not shown; every row, file line
    // or not, carries both columns so the text lines up.
    expect(rows.map(gutters)).toEqual([
      ["", ""],
      ["9", "9"],
      ["10", ""],
      ["", ""],
      ["", "10"],
      ["11", "11"],
      ["", ""],
      ["120", "120"],
      ["", "121"],
    ]);
    // The numbers sit before the text, not inside it: the text cell is still
    // exactly the patch line.
    for (const row of rows) {
      const [oldCol, newCol] = Array.from(row.querySelectorAll(".wiv2-diff-gutter"));
      const text = textCell(row);
      expect(
        oldCol.compareDocumentPosition(newCol) & Node.DOCUMENT_POSITION_FOLLOWING,
      ).toBeTruthy();
      expect(newCol.compareDocumentPosition(text) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
      expect(text.querySelector(".wiv2-diff-gutter")).toBeNull();
    }
    expect(rows.map((row) => textCell(row).textContent)).toEqual(lines.slice(3));
  });
});

describe("FilesPanel SVG preview", () => {
  function mockFiles(paths: string[], content: string) {
    vi.spyOn(authServices.workItemService, "getFiles").mockResolvedValue({
      worktreePath: "/tmp/wt",
      files: paths.map((path) => ({ path, changeStatus: "modified" as const })),
    });
    vi.spyOn(authServices.workItemService, "getFileContent").mockImplementation(
      async (_id: string, path: string) => ({
        path,
        changeStatus: "modified" as const,
        content,
        diff: null,
        // The server serves SVG as text, deliberately — never as an inline
        // image — so these stay null, as they do for any other text file.
        isBinary: false,
        imageMimeType: null,
        imageBase64: null,
      }),
    );
  }

  async function open(name: string) {
    await act(async () => {
      fireEvent.click(screen.getByText(name));
      await Promise.resolve();
    });
  }

  async function click(name: string) {
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name }));
      await Promise.resolve();
    });
  }

  const CIRCLE = '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 8 8"><circle r="4"/></svg>';

  test("offers Preview for an SVG and draws it as an image, leaving Code intact", async () => {
    mockFiles(["logo.svg", "a.ts"], CIRCLE);
    await renderPanel(makeWorkItem());

    await open("logo.svg");
    expect(screen.getByRole("button", { name: "Preview" })).toBeTruthy();
    // Code stays the default, syntax-coloured as any other markup.
    expect(document.querySelector(".wiv2-code")).toBeTruthy();

    await click("Preview");
    const img = screen.getByRole("img") as HTMLImageElement;
    expect(img.getAttribute("alt")).toBe("Rendered contents of SVG file logo.svg");
    expect(img.getAttribute("src")).toBe(
      `data:image/svg+xml;charset=utf-8,${encodeURIComponent(CIRCLE)}`,
    );
    // Drawn as a picture, not spliced into the document as live markup.
    expect(document.querySelector(".wiv2-files-content svg")).toBeNull();
    expect(document.querySelector(".wiv2-code")).toBeNull();

    // Back to Code, and the file reads as its own source again.
    await click("Code");
    expect(document.querySelector(".wiv2-code")).toBeTruthy();
    expect(screen.queryByRole("img")).toBeNull();
    expect(screen.getByText("circle")).toBeTruthy();

    // A file with no preview still has none to offer.
    await open("a.ts");
    expect(screen.queryByRole("button", { name: "Preview" })).toBeNull();
  });

  test("keeps a script-bearing SVG inert: no element, no inline markup, no execution", async () => {
    const hostile =
      '<svg xmlns="http://www.w3.org/2000/svg"><script>window.__pwned = true;</script></svg>';
    mockFiles(["hostile.svg"], hostile);
    await renderPanel(makeWorkItem());

    await open("hostile.svg");
    await click("Preview");

    // The markup only ever reaches the DOM percent-encoded inside an <img>
    // src, which no browser executes; nothing is parsed into the document.
    const img = screen.getByRole("img") as HTMLImageElement;
    expect(img.getAttribute("src")).toBe(
      `data:image/svg+xml;charset=utf-8,${encodeURIComponent(hostile)}`,
    );
    expect(document.querySelector(".wiv2-files-content svg")).toBeNull();
    expect(document.querySelector(".wiv2-files-content script")).toBeNull();
  });

  test("says an empty SVG is empty rather than drawing a broken image", async () => {
    mockFiles(["empty.svg"], "");
    await renderPanel(makeWorkItem());

    await open("empty.svg");
    await click("Preview");

    // The toolbar says Preview, so the pane must not quietly show the code view.
    expect(screen.getByRole("button", { name: "Preview" }).getAttribute("aria-pressed")).toBe(
      "true",
    );
    expect(screen.getByText(/This file is empty/)).toBeTruthy();
    expect(screen.queryByRole("img")).toBeNull();
    expect(document.querySelector(".wiv2-code")).toBeNull();
  });

  test("says so when the markup will not draw, and recovers on the next file", async () => {
    mockFiles(["broken.svg", "logo.svg"], "");
    vi.spyOn(authServices.workItemService, "getFileContent").mockImplementation(
      async (_id: string, path: string) => ({
        path,
        changeStatus: "modified" as const,
        content: path === "broken.svg" ? "<svg><not closed" : CIRCLE,
        diff: null,
        isBinary: false,
        imageMimeType: null,
        imageBase64: null,
      }),
    );
    await renderPanel(makeWorkItem());

    await open("broken.svg");
    await click("Preview");
    await act(async () => {
      fireEvent.error(screen.getByRole("img"));
      await Promise.resolve();
    });
    expect(screen.getByText(/could not be drawn/)).toBeTruthy();

    // The failure belongs to that file, not to the viewer: the next SVG draws.
    await open("logo.svg");
    expect(screen.queryByText(/could not be drawn/)).toBeNull();
    expect(screen.getByRole("img")).toBeTruthy();
  });

  test("redraws in place when a refresh corrects markup the browser refused", async () => {
    let markup = "<svg><not closed";
    vi.spyOn(authServices.workItemService, "getFiles").mockResolvedValue({
      worktreePath: "/tmp/wt",
      files: [{ path: "fixing.svg", changeStatus: "modified" as const }],
    });
    vi.spyOn(authServices.workItemService, "getFileContent").mockImplementation(
      async (_id: string, path: string) => ({
        path,
        changeStatus: "modified" as const,
        content: markup,
        diff: null,
        isBinary: false,
        imageMimeType: null,
        imageBase64: null,
      }),
    );

    const workItem = makeWorkItem();
    let view!: ReturnType<typeof render>;
    await act(async () => {
      view = render(<FilesPanel workItem={workItem} />);
      await Promise.resolve();
    });
    await open("fixing.svg");
    await click("Preview");
    await act(async () => {
      fireEvent.error(screen.getByRole("img"));
      await Promise.resolve();
    });
    expect(screen.getByText(/could not be drawn/)).toBeTruthy();

    // The run fixes the file. The background refresh is silent — it brings the
    // new bytes in without unmounting the viewer — so recovering here is the
    // component's own doing, where the case above recovers by being remounted.
    markup = CIRCLE;
    await rerenderThroughDebounce(
      view,
      FILES_REFRESH_DEBOUNCE_MS,
      <FilesPanel workItem={{ ...workItem, currentNodeLabel: "next-node" }} />,
    );
    expect(screen.queryByText(/could not be drawn/)).toBeNull();
    expect(screen.getByRole("img")).toBeTruthy();
  });

  test("falls back to Code when a preview-mode selection lands on a plain file", async () => {
    mockFiles(["logo.svg", "a.ts"], CIRCLE);
    await renderPanel(makeWorkItem());

    await open("logo.svg");
    await click("Preview");
    expect(screen.getByRole("img")).toBeTruthy();

    await open("a.ts");
    expect(screen.queryByRole("img")).toBeNull();
    expect(screen.getByRole("button", { name: "Code" }).getAttribute("aria-pressed")).toBe("true");

    // Going back restores the preview the user asked for.
    await open("logo.svg");
    expect(screen.getByRole("img")).toBeTruthy();
  });
});

describe("FilesPanel editing", () => {
  /** A work item parked on a human — the only state a file is editable in. */
  function parked(overrides: Partial<WorkItem> = {}): WorkItem {
    return makeWorkItem({ status: WorkItemStatus.HumanFeedback, ...overrides });
  }

  const TEXT_FILE: WorktreeFileContent = {
    path: "a.ts",
    changeStatus: "none",
    content: "before",
    diff: null,
    isBinary: false,
    imageMimeType: null,
    imageBase64: null,
  };

  function mockOneFile(content: Partial<WorktreeFileContent> = {}) {
    const getFiles = vi.spyOn(authServices.workItemService, "getFiles").mockResolvedValue({
      worktreePath: "/tmp/wt",
      files: [{ path: "a.ts", changeStatus: "none" }],
    });
    const getFileContent = vi
      .spyOn(authServices.workItemService, "getFileContent")
      .mockResolvedValue({ ...TEXT_FILE, ...content });
    return { getFiles, getFileContent };
  }

  async function open(name: string) {
    await act(async () => {
      fireEvent.click(screen.getByText(name));
      await Promise.resolve();
    });
  }

  async function click(name: string | RegExp) {
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name }));
      await Promise.resolve();
    });
  }

  async function type(text: string, path = "a.ts") {
    await act(async () => {
      fireEvent.change(screen.getByLabelText(`Contents of ${path}`), { target: { value: text } });
      await Promise.resolve();
    });
  }

  /** Two files and a save that only resolves when the test says so. */
  function mockTwoFilesWithHeldSave() {
    const getFiles = vi.spyOn(authServices.workItemService, "getFiles").mockResolvedValue({
      worktreePath: "/tmp/wt",
      files: [
        { path: "a.ts", changeStatus: "none" },
        { path: "b.ts", changeStatus: "none" },
      ],
    });
    vi.spyOn(authServices.workItemService, "getFileContent").mockImplementation(
      async (_id: string, path: string) => ({
        ...TEXT_FILE,
        path,
        content: path === "a.ts" ? "before" : "the other file",
      }),
    );
    let finishSave!: (saved: WorktreeFileContent) => void;
    vi.spyOn(authServices.workItemService, "saveFileContent").mockReturnValue(
      new Promise<WorktreeFileContent>((resolve) => {
        finishSave = resolve;
      }),
    );
    return { getFiles, finishSave: (saved: WorktreeFileContent) => finishSave(saved) };
  }

  test("marks in the Code view what the diff changed", async () => {
    mockOneFile({
      content: "one\ntwo\nthree\n",
      diff: "@@ -1,4 +1,3 @@\n-1\n+one\n two\n three\n-four",
    });
    await renderPanel(parked());
    await open("a.ts");

    const rows = [...document.querySelectorAll(".wiv2-code-line")];
    expect(rows.map((row) => row.className.replace(/wiv2-code-/g, ""))).toEqual([
      "line added",
      "line",
      "line removed-below",
    ]);
    expect(screen.queryByText(/changed since the selected commits/)).toBeNull();
  });

  test("marks nothing, and says why, when the file is not the one the diff describes", async () => {
    mockOneFile({ content: "moved on\n", diff: "@@ -1 +1 @@\n-1\n+one" });
    await renderPanel(parked());
    await open("a.ts");

    expect(screen.getByText(/changed since the selected commits/)).toBeTruthy();
    expect(document.querySelector(".wiv2-code-added")).toBeNull();
  });

  test("numbers the editor's lines, the empty one after a trailing newline included", async () => {
    mockOneFile({ content: "one\ntwo\n" });
    await renderPanel(parked());
    await open("a.ts");
    await click("Edit");
    const numbers = () => document.querySelector(".wiv2-code-editor-gutter")!;

    expect(numbers().textContent).toBe("1\n2\n3");
    expect(numbers().getAttribute("aria-hidden")).toBe("true");
    await type("one\ntwo\nthree\n");
    expect(numbers().textContent).toBe("1\n2\n3\n4");
    await type("one");
    expect(numbers().textContent).toBe("1");
  });

  test("writes the edited file back and redraws from what was saved", async () => {
    const { getFiles } = mockOneFile();
    const save = vi.spyOn(authServices.workItemService, "saveFileContent").mockResolvedValue({
      ...TEXT_FILE,
      changeStatus: "modified",
      content: "after",
      diff: "@@ -1 +1 @@\n-before\n+after",
    });

    await renderPanel(parked());
    await open("a.ts");
    await click("Edit");
    await type("after");
    await click("Save");

    expect(save).toHaveBeenCalledWith("wi-1", "a.ts", "after");
    // The editor closes onto the saved file, and the answer the save gave —
    // not the content the editor started from — is what the viewer now shows.
    expect(screen.queryByLabelText("Contents of a.ts")).toBeNull();
    expect(screen.getByText("after")).toBeTruthy();
    await click("Diff");
    expect(screen.getByText("+after")).toBeTruthy();
    // The tree is re-pulled too: this file's badge just went none → M.
    expect(getFiles).toHaveBeenCalledTimes(2);
  });

  test("cancel discards the edit and restores the loaded file", async () => {
    mockOneFile();
    const save = vi.spyOn(authServices.workItemService, "saveFileContent");

    await renderPanel(parked());
    await open("a.ts");
    await click("Edit");
    await type("scribbled over");
    await click("Cancel");

    expect(save).not.toHaveBeenCalled();
    expect(screen.queryByText("scribbled over")).toBeNull();
    expect(screen.getByText("before")).toBeTruthy();
    expect(screen.getByRole("button", { name: "Edit" })).toBeTruthy();
  });

  test("a refused save keeps the draft rather than losing the user's text", async () => {
    mockOneFile();
    // The file was deleted, made binary, or the worktree went away under the
    // editor — every one of these comes back as a refusal, and the text the
    // user typed exists nowhere but this textarea.
    vi.spyOn(authServices.workItemService, "saveFileContent").mockRejectedValue({
      message: "File is not an editable text file in this worktree.",
    });

    await renderPanel(parked());
    await open("a.ts");
    await click("Edit");
    await type("still mine");
    await click("Save");

    expect(screen.getByText(/not an editable text file/)).toBeTruthy();
    expect((screen.getByLabelText("Contents of a.ts") as HTMLTextAreaElement).value).toBe(
      "still mine",
    );
    // The editor stays open on a write that never happened, so Save can be
    // tried again — it does not close as though it had gone through.
    expect(screen.getByRole("button", { name: "Save" })).toBeTruthy();
  });

  test("a save that lands after the user moved on leaves the new file alone", async () => {
    const { finishSave } = mockTwoFilesWithHeldSave();

    await renderPanel(parked());
    await open("a.ts");
    await click("Edit");
    await type("saved text");
    await click("Save");

    // The tree is not disabled while the save is in flight, and the file the
    // user clicks loads its own content straight away.
    await open("b.ts");
    expect(screen.getByText("the other file")).toBeTruthy();

    await act(async () => {
      finishSave({ ...TEXT_FILE, path: "a.ts", changeStatus: "modified", content: "saved text" });
      await Promise.resolve();
      await Promise.resolve();
    });

    // The answer describes a.ts, so it must not land on b.ts — drawn there it
    // would show one file's text under another's path, and the next save would
    // write it into that file.
    expect(screen.getByText("the other file")).toBeTruthy();
    expect(screen.queryByText("saved text")).toBeNull();
  });

  test("a save in flight on one file leaves the next file's editor writable", async () => {
    mockTwoFilesWithHeldSave();

    await renderPanel(parked());
    await open("a.ts");
    await click("Edit");
    await type("saved text");
    await click("Save");

    // The save for a.ts is still out. Editing b.ts is a different file's edit,
    // so it must not be held read-only waiting on it.
    await open("b.ts");
    await click("Edit");
    const box = screen.getByLabelText("Contents of b.ts") as HTMLTextAreaElement;
    expect(box.readOnly).toBe(false);

    await type("typed while a.ts saves", "b.ts");
    expect((screen.getByLabelText("Contents of b.ts") as HTMLTextAreaElement).value).toBe(
      "typed while a.ts saves",
    );
    expect(screen.getByRole("button", { name: "Save" }).hasAttribute("disabled")).toBe(false);
  });

  test("a save that lands after the work item changed reaches none of the new one", async () => {
    const { getFiles, finishSave } = mockTwoFilesWithHeldSave();

    let view!: ReturnType<typeof render>;
    await act(async () => {
      view = render(<FilesPanel workItem={parked()} />);
      await Promise.resolve();
    });
    await open("a.ts");
    await click("Edit");
    await type("saved text");
    await click("Save");

    // The dialog is handed a different work item — a different worktree, a
    // different set of files — while the save is still out.
    await act(async () => {
      view.rerender(panelFor(parked({ id: "wi-2", worktreePath: "/tmp/wt-2" })));
      await Promise.resolve();
      await Promise.resolve();
    });
    // Nothing of the previous item is left on screen to be written back.
    expect(screen.getByText(/Select a file to view its contents/)).toBeTruthy();

    const refreshesBefore = getFiles.mock.calls.length;
    await act(async () => {
      finishSave({ ...TEXT_FILE, path: "a.ts", changeStatus: "modified", content: "saved text" });
      await Promise.resolve();
      await Promise.resolve();
    });

    // The answer describes a file in the worktree the panel has left. Drawing
    // it here would put one item's file under another item's tree, and the next
    // save would write it into that item.
    expect(screen.queryByText("saved text")).toBeNull();
    expect(screen.getByText(/Select a file to view its contents/)).toBeTruthy();
    // Its list refresh is the previous item's too, and would have replaced this
    // item's tree with that one's files.
    expect(getFiles.mock.calls.length).toBe(refreshesBefore);
  });

  test("moving to another work item empties the viewer rather than keeping its file", async () => {
    mockOneFile();

    let view!: ReturnType<typeof render>;
    await act(async () => {
      view = render(<FilesPanel workItem={parked()} />);
      await Promise.resolve();
    });
    await open("a.ts");
    expect(screen.getByText("before")).toBeTruthy();

    await act(async () => {
      view.rerender(panelFor(parked({ id: "wi-2", worktreePath: "/tmp/wt-2" })));
      await Promise.resolve();
      await Promise.resolve();
    });

    // The path belonged to the item before it, and may not exist in this one.
    expect(screen.queryByText("before")).toBeNull();
    expect(screen.getByText("No file selected")).toBeTruthy();
  });

  test("offers no edit while the run still owns the worktree", async () => {
    mockOneFile();

    // Running, not parked: the agent is the one writing in there.
    await renderPanel(makeWorkItem({ status: WorkItemStatus.Running }));
    await open("a.ts");

    expect(screen.getByText("before")).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Edit" })).toBeNull();
  });

  test("a run that starts again mid-edit withdraws Save but keeps the text", async () => {
    mockOneFile();

    const workItem = parked();
    let view!: ReturnType<typeof render>;
    await act(async () => {
      view = render(<FilesPanel workItem={workItem} />);
      await Promise.resolve();
    });
    await open("a.ts");
    await click("Edit");
    await type("half-finished");

    // The item leaves human feedback while the editor is open.
    await act(async () => {
      view.rerender(<FilesPanel workItem={{ ...workItem, status: WorkItemStatus.Running }} />);
      await Promise.resolve();
      await Promise.resolve();
    });

    // The draft is the only copy of this text, so it is not thrown away — but
    // it can no longer be written into a worktree the agent has taken back.
    expect((screen.getByLabelText("Contents of a.ts") as HTMLTextAreaElement).value).toBe(
      "half-finished",
    );
    expect(screen.getByText(/can no longer be saved/)).toBeTruthy();
    expect(screen.getByRole("button", { name: "Save" }).hasAttribute("disabled")).toBe(true);
    // Cancel still works, or the editor would be a trap.
    expect(screen.getByRole("button", { name: "Cancel" }).hasAttribute("disabled")).toBe(false);

    await click("Cancel");
    expect(screen.queryByLabelText("Contents of a.ts")).toBeNull();
    expect(screen.getByText("before")).toBeTruthy();
  });

  test("a file load that lands after the work item changed is dropped", async () => {
    vi.spyOn(authServices.workItemService, "getFiles").mockResolvedValue({
      worktreePath: "/tmp/wt",
      files: [{ path: "a.ts", changeStatus: "none" }],
    });
    let finishLoad!: (file: WorktreeFileContent) => void;
    vi.spyOn(authServices.workItemService, "getFileContent").mockReturnValue(
      new Promise<WorktreeFileContent>((resolve) => {
        finishLoad = resolve;
      }),
    );

    const workItem = parked();
    let view!: ReturnType<typeof render>;
    await act(async () => {
      view = render(<FilesPanel workItem={workItem} />);
      await Promise.resolve();
    });
    await open("a.ts");

    // The item changes while that file is still being fetched.
    await act(async () => {
      view.rerender(panelFor(parked({ id: "wi-2", worktreePath: "/tmp/wt-2" })));
      await Promise.resolve();
      await Promise.resolve();
    });

    await act(async () => {
      finishLoad({ ...TEXT_FILE, content: "from the item we left" });
      await Promise.resolve();
      await Promise.resolve();
    });

    // Held onto, it would sit behind a selection that no longer names it —
    // drawn nowhere, but enough to offer an Edit for it.
    expect(screen.queryByText("from the item we left")).toBeNull();
    expect(screen.getByText("No file selected")).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Edit" })).toBeNull();
  });

  test("a background refresh leaves an open editor's unsaved text alone", async () => {
    const { getFileContent } = mockOneFile();

    const workItem = parked();
    let view!: ReturnType<typeof render>;
    await act(async () => {
      view = render(<FilesPanel workItem={workItem} />);
      await Promise.resolve();
    });
    await open("a.ts");
    await click("Edit");
    await type("unsaved work");

    // The run advances and the parent hands down a fresh work item while the
    // editor is open. The silent re-pull that keeps the viewer current would
    // take the draft with it, so it must not run for the file being edited.
    getFileContent.mockResolvedValue({ ...TEXT_FILE, content: "refreshed by the run" });
    await rerenderThroughDebounce(
      view,
      FILES_REFRESH_DEBOUNCE_MS,
      <FilesPanel workItem={{ ...workItem, currentNodeLabel: "next-node" }} />,
    );

    expect((screen.getByLabelText("Contents of a.ts") as HTMLTextAreaElement).value).toBe(
      "unsaved work",
    );
    expect(getFileContent).toHaveBeenCalledTimes(1);

    // Once the edit is out of the way the viewer catches up again.
    await click("Cancel");
    await rerenderThroughDebounce(
      view,
      FILES_REFRESH_DEBOUNCE_MS,
      <FilesPanel workItem={{ ...workItem, currentNodeLabel: "later-node" }} />,
    );
    expect(screen.getByText("refreshed by the run")).toBeTruthy();
  });

  test("offers no edit for a binary, an image or a file that is not on disk", async () => {
    const cases: {
      label: string;
      content: Partial<WorktreeFileContent>;
      shown: () => unknown;
    }[] = [
      {
        label: "binary",
        content: { content: null, isBinary: true },
        shown: () => screen.getByText(/Binary file/),
      },
      {
        label: "image",
        content: {
          content: null,
          isBinary: true,
          imageMimeType: "image/png",
          imageBase64: "iVBORw0KGgo=",
        },
        shown: () => screen.getByRole("img"),
      },
      {
        label: "deleted",
        content: { content: null, changeStatus: "deleted" },
        shown: () => screen.getByText(/no content to display/),
      },
    ];

    for (const { label, content, shown } of cases) {
      mockOneFile(content);
      await renderPanel(parked());
      await open("a.ts");
      // The file did arrive — it is drawn as the viewer's non-text case, which
      // is what has no Edit to offer.
      expect(shown(), label).toBeTruthy();
      expect(screen.queryByRole("button", { name: "Edit" }), label).toBeNull();
      cleanup();
      vi.restoreAllMocks();
    }
  });

  test("offers no edit outside the code view", async () => {
    mockOneFile({ changeStatus: "modified", diff: "@@ -1 +1 @@\n-was\n+before" });

    await renderPanel(parked());
    await open("a.ts");
    expect(screen.getByRole("button", { name: "Edit" })).toBeTruthy();

    await click("Diff");
    expect(screen.queryByRole("button", { name: "Edit" })).toBeNull();
  });
});

describe("FilesPanel download", () => {
  function file(path: string, overrides: Partial<WorktreeFileContent> = {}): WorktreeFileContent {
    return {
      path,
      changeStatus: "none",
      content: "hello",
      diff: null,
      isBinary: false,
      imageMimeType: null,
      imageBase64: null,
      ...overrides,
    };
  }

  /** A tree of top-level files whose content is built per path. */
  function mockFiles(
    paths: string[],
    contentFor: (path: string) => Partial<WorktreeFileContent> = () => ({}),
  ) {
    vi.spyOn(authServices.workItemService, "getFiles").mockResolvedValue({
      worktreePath: "/tmp/wt",
      files: paths.map((path) => ({ path, changeStatus: "none" as const })),
    });
    return vi
      .spyOn(authServices.workItemService, "getFileContent")
      .mockImplementation(async (_id: string, path: string) => file(path, contentFor(path)));
  }

  type HeldDownload = {
    id: string;
    path: string;
    resolve: (blob: Blob) => void;
    reject: (error: unknown) => void;
  };

  /** Every download stays in flight until the test settles it. */
  function holdDownloads() {
    const held: HeldDownload[] = [];
    const spy = vi
      .spyOn(authServices.workItemService, "downloadFile")
      .mockImplementation(
        (id: string, path: string) =>
          new Promise<Blob>((resolve, reject) => held.push({ id, path, resolve, reject })),
      );
    return { held, spy };
  }

  /** What the panel handed over to be saved. */
  function captureSaves() {
    return { save: vi.spyOn(saveBlobModule, "saveBlob").mockImplementation(() => {}) };
  }

  async function renderView(workItem: WorkItem) {
    let view!: ReturnType<typeof render>;
    await act(async () => {
      view = render(<FilesPanel workItem={workItem} />);
      await Promise.resolve();
    });
    return view;
  }

  async function switchTo(view: ReturnType<typeof render>, workItem: WorkItem) {
    await act(async () => {
      view.rerender(panelFor(workItem));
      await Promise.resolve();
      await Promise.resolve();
    });
  }

  /** Opens a file from the tree — its row, not the toolbar's copy of the path. */
  async function open(path: string) {
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: path }));
      await Promise.resolve();
    });
  }

  async function clickButton(name: string) {
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name }));
      await Promise.resolve();
    });
  }

  /** Settles a held download and lets everything that follows it run out. */
  async function settleDownload(run: () => void) {
    await act(async () => {
      run();
      await new Promise((r) => setTimeout(r, 0));
    });
  }

  const downloadButton = () =>
    screen.queryByRole("button", { name: "Download" }) as HTMLButtonElement | null;

  /** The viewer toolbar's buttons, in order — the one the mode toggle sits in. */
  const toolbarButtons = () =>
    Array.from(
      screen.getByRole("group", { name: "Viewer mode" }).parentElement!.querySelectorAll("button"),
    );

  test("offers Download at the end of the toolbar for every kind of file, in every mode", async () => {
    const cases: { path: string; content: Partial<WorktreeFileContent>; shown: () => unknown }[] = [
      { path: "a.ts", content: {}, shown: () => screen.getByText("hello") },
      {
        path: "logo.png",
        content: {
          content: null,
          isBinary: true,
          imageMimeType: "image/png",
          imageBase64: "iVBORw0KGgo=",
        },
        shown: () => screen.getByRole("img"),
      },
      {
        path: "blob.bin",
        content: { content: null, isBinary: true },
        shown: () => screen.getByText(/Binary file/),
      },
      {
        // Past the inlining cap an image arrives in the plain binary shape.
        path: "huge.png",
        content: { content: null, isBinary: true },
        shown: () => screen.getByText(/Binary file/),
      },
      { path: "notes.md", content: {}, shown: () => screen.getByText("hello") },
    ];

    for (const { path, content, shown } of cases) {
      mockFiles([path], () => content);
      // Parked, so a text file also has its Edit — Download still comes last.
      await renderView(makeWorkItem({ status: WorkItemStatus.HumanFeedback }));
      await open(path);
      expect(shown(), path).toBeTruthy();

      for (const mode of ["Code", "Diff", ...(path.endsWith(".md") ? ["Preview"] : [])]) {
        await clickButton(mode);
        const buttons = toolbarButtons();
        expect(downloadButton(), `${path} ${mode}`).toBeTruthy();
        expect(buttons[buttons.length - 1], `${path} ${mode}`).toBe(downloadButton());
        expect(downloadButton()!.disabled, `${path} ${mode}`).toBe(false);
      }
      cleanup();
      vi.restoreAllMocks();
    }
  });

  test("offers no Download with no file open, while it loads, when it failed, or once deleted", async () => {
    mockFiles(["a.ts"]);
    await renderView(makeWorkItem());
    expect(screen.getByText("No file selected")).toBeTruthy();
    expect(downloadButton()).toBeNull();
    cleanup();
    vi.restoreAllMocks();

    mockFiles(["a.ts"]);
    vi.spyOn(authServices.workItemService, "getFileContent").mockReturnValue(
      new Promise<WorktreeFileContent>(() => {}),
    );
    await renderView(makeWorkItem());
    await open("a.ts");
    expect(screen.getByText("Loading…")).toBeTruthy();
    expect(downloadButton()).toBeNull();
    cleanup();
    vi.restoreAllMocks();

    mockFiles(["a.ts"]);
    vi.spyOn(authServices.workItemService, "getFileContent").mockRejectedValue({
      message: "File not found in worktree.",
    });
    await renderView(makeWorkItem());
    await open("a.ts");
    expect(screen.getByText("File not found in worktree.")).toBeTruthy();
    expect(downloadButton()).toBeNull();
    cleanup();
    vi.restoreAllMocks();

    // Deleted on the branch: the viewer has something to show — the diff —
    // but there is nothing on disk to save.
    mockFiles(["a.ts"], () => ({
      changeStatus: "deleted",
      content: null,
      diff: "@@ -1 +0,0 @@\n-gone",
    }));
    await renderView(makeWorkItem());
    await open("a.ts");
    expect(screen.getByText(/no content to display/)).toBeTruthy();
    expect(downloadButton()).toBeNull();
    await clickButton("Diff");
    expect(screen.getByText("-gone")).toBeTruthy();
    expect(downloadButton()).toBeNull();
  });

  test("a file the server cannot read shows the server's permission message in the viewer", async () => {
    mockFiles(["shot.png"]);
    vi.spyOn(authServices.workItemService, "getFileContent").mockRejectedValue({
      status: 403,
      message: "File can't be read: permission denied.",
    });
    await renderView(makeWorkItem());
    await open("shot.png");
    expect(screen.getByText("File can't be read: permission denied.")).toBeTruthy();
  });

  test("Download is withdrawn while the editor is open, so a draft is never what gets saved", async () => {
    mockFiles(["a.ts"]);
    const { spy } = holdDownloads();

    await renderView(makeWorkItem({ status: WorkItemStatus.HumanFeedback }));
    await open("a.ts");
    await clickButton("Edit");
    await act(async () => {
      fireEvent.change(screen.getByLabelText("Contents of a.ts"), {
        target: { value: "unsaved" },
      });
      await Promise.resolve();
    });

    expect(downloadButton()!.disabled).toBe(true);
    await act(async () => {
      fireEvent.click(downloadButton()!);
      await Promise.resolve();
    });
    expect(spy).not.toHaveBeenCalled();

    await clickButton("Cancel");
    expect(downloadButton()!.disabled).toBe(false);
  });

  test("saves the server's bytes under the file's own name and leaves the viewer as it was", async () => {
    vi.spyOn(authServices.workItemService, "getFiles").mockResolvedValue({
      worktreePath: "/tmp/wt",
      files: [{ path: "src/a/b.png", changeStatus: "none" }],
    });
    const getFileContent = vi
      .spyOn(authServices.workItemService, "getFileContent")
      .mockResolvedValue(
        file("src/a/b.png", {
          changeStatus: "modified",
          content: null,
          isBinary: true,
          diff: "Binary files differ",
        }),
      );
    const { held, spy } = holdDownloads();
    const { save } = captureSaves();

    await renderView(makeWorkItem());
    for (const folder of ["src", "a"]) {
      await act(async () => {
        fireEvent.click(screen.getByText(folder));
        await Promise.resolve();
      });
    }
    await open("b.png");
    await clickButton("Diff");
    await clickButton("Download");

    expect(spy).toHaveBeenCalledTimes(1);
    expect(spy).toHaveBeenCalledWith("wi-1", "src/a/b.png");
    const blob = new Blob([new Uint8Array([0x89, 0x50, 0x00, 0xff])]);
    await act(async () => {
      held[0].resolve(blob);
    });

    // The very bytes the server answered with, under the path's last segment.
    expect(save).toHaveBeenCalledWith(blob, "b.png");

    // Saving a copy is not a navigation: same file, same mode, same pane.
    expect(screen.getByRole("button", { name: "Diff" }).getAttribute("aria-pressed")).toBe("true");
    expect(screen.getByText("src/a/b.png")).toBeTruthy();
    expect(screen.getByText("Binary files differ")).toBeTruthy();
    expect(getFileContent).toHaveBeenCalledTimes(1);
  });

  test("Download is held while it runs and offered again once it settles, either way", async () => {
    mockFiles(["a.ts"]);
    const { held } = holdDownloads();
    captureSaves();

    await renderView(makeWorkItem());
    await open("a.ts");

    await clickButton("Download");
    expect(downloadButton()!.disabled).toBe(true);
    await settleDownload(() => held[0].resolve(new Blob(["x"])));
    expect(downloadButton()!.disabled).toBe(false);

    await clickButton("Download");
    expect(downloadButton()!.disabled).toBe(true);
    await settleDownload(() => held[1].reject({ status: 500, message: "boom" }));
    expect(downloadButton()!.disabled).toBe(false);
  });

  test("a failed download says why, and the message goes with the file and the item", async () => {
    mockFiles(["a.ts", "b.ts"]);
    const { held } = holdDownloads();
    captureSaves();

    const view = await renderView(makeWorkItem());
    await open("a.ts");
    await clickButton("Download");
    await settleDownload(() =>
      held[0].reject({ status: 404, message: "File not found in worktree." }),
    );

    const shown = screen.getByText("File not found in worktree.");
    expect(shown.classList.contains("preview-error")).toBe(true);
    // The file itself is still on screen; only the download failed.
    expect(screen.getByText("hello")).toBeTruthy();

    await open("b.ts");
    expect(screen.queryByText("File not found in worktree.")).toBeNull();

    // With nothing to say, the error still says something.
    await clickButton("Download");
    await settleDownload(() => held[1].reject({}));
    expect(screen.getByText("Failed to download file.")).toBeTruthy();

    await switchTo(view, makeWorkItem({ id: "wi-2", worktreePath: "/tmp/wt-2" }));
    expect(screen.queryByText("Failed to download file.")).toBeNull();
  });

  test("a download that fails after the user moved on says nothing on the new file or item", async () => {
    mockFiles(["a.ts", "b.ts"]);
    const { held } = holdDownloads();
    captureSaves();

    const view = await renderView(makeWorkItem());
    await open("a.ts");
    await clickButton("Download");
    await open("b.ts");
    await settleDownload(() => held[0].reject({ message: "left behind on a.ts" }));
    expect(screen.queryByText("left behind on a.ts")).toBeNull();

    await clickButton("Download");
    await switchTo(view, makeWorkItem({ id: "wi-2", worktreePath: "/tmp/wt-2" }));
    await settleDownload(() => held[1].reject({ message: "left behind on wi-1" }));
    expect(screen.queryByText("left behind on wi-1")).toBeNull();
  });

  test("another item's download of the same path neither holds nor frees this one's", async () => {
    mockFiles(["README.md"]);
    const { held, spy } = holdDownloads();
    captureSaves();

    const view = await renderView(makeWorkItem());
    await open("README.md");
    await clickButton("Download");

    await switchTo(view, makeWorkItem({ id: "wi-2", worktreePath: "/tmp/wt-2" }));
    await open("README.md");
    // wi-1's README.md is still in flight, but this is wi-2's.
    expect(downloadButton()!.disabled).toBe(false);

    await clickButton("Download");
    expect(spy).toHaveBeenLastCalledWith("wi-2", "README.md");
    expect(downloadButton()!.disabled).toBe(true);

    await settleDownload(() => held[0].reject({ message: "wi-1 failed" }));
    expect(downloadButton()!.disabled).toBe(true);
    expect(screen.queryByText("wi-1 failed")).toBeNull();

    await settleDownload(() => held[1].resolve(new Blob(["readme"])));
    expect(downloadButton()!.disabled).toBe(false);
  });

  test("another file's download neither holds nor frees this one's", async () => {
    mockFiles(["x.ts", "y.ts"]);
    const { held } = holdDownloads();
    captureSaves();

    await renderView(makeWorkItem());
    await open("x.ts");
    await clickButton("Download");

    await open("y.ts");
    expect(downloadButton()!.disabled).toBe(false);
    await clickButton("Download");

    await open("x.ts");
    expect(downloadButton()!.disabled).toBe(true);

    await settleDownload(() => held[1].resolve(new Blob(["y"])));
    expect(downloadButton()!.disabled).toBe(true);

    await settleDownload(() => held[0].resolve(new Blob(["x"])));
    expect(downloadButton()!.disabled).toBe(false);
  });
});

describe("FilesPanel diff range", () => {
  const BASE = "ba5e".repeat(10);
  const C1 = "c1".repeat(20);
  const C2 = "c2".repeat(20);
  const C3 = "c3".repeat(20);
  /** Three commits on the run branch, newest first, as the server lists them. */
  const COMMITS: WorktreeCommits = {
    baseSha: BASE,
    commits: [
      { sha: C3, parentSha: C2, subject: "Third change" },
      { sha: C2, parentSha: C1, subject: "Second change" },
      { sha: C1, parentSha: BASE, subject: "First change" },
    ],
  };

  const FILE: WorktreeFileContent = {
    path: "a.ts",
    changeStatus: "modified",
    content: "text",
    diff: null,
    isBinary: false,
    imageMimeType: null,
    imageBase64: null,
  };

  function listing(...files: WorktreeFileEntry[]): WorktreeFiles {
    return { worktreePath: "/tmp/wt", files };
  }

  function mockCommits(list: () => Promise<WorktreeCommits>) {
    return vi
      .spyOn(authServices.workItemService, "getFileCommits")
      .mockImplementation(async () => list());
  }

  function mockFiles(files: (range?: WorktreeDiffRange) => WorktreeFileEntry[]) {
    return vi
      .spyOn(authServices.workItemService, "getFiles")
      .mockImplementation(async (_id: string, range?: WorktreeDiffRange) =>
        listing(...files(range)),
      );
  }

  /** Calls that only answer when the test says so, each with the arguments it was made with. */
  function held<T>() {
    const calls: { args: unknown[]; resolve: (value: T) => void; settled: boolean }[] = [];
    const impl = (...args: unknown[]) =>
      new Promise<T>((resolve) => {
        calls.push({ args, resolve, settled: false });
      });
    const answer = async (match: (args: unknown[]) => boolean, value: T) => {
      for (const call of calls) {
        if (call.settled || !match(call.args)) continue;
        call.settled = true;
        call.resolve(value);
      }
      await settle(4);
    };
    return { calls, impl, answer };
  }

  async function mount(workItem: WorkItem) {
    let view!: ReturnType<typeof render>;
    let runs = 0;
    await act(async () => {
      view = render(<FilesPanel workItem={workItem} />);
    });
    await settle(4);
    return {
      /** The parent hands down a fresh copy of the same item, as it does when the run advances. */
      refresh: async () => {
        await rerenderThroughDebounce(
          view,
          FILES_REFRESH_DEBOUNCE_MS,
          <FilesPanel workItem={{ ...workItem, currentLoopRunId: `run-${++runs}` }} />,
        );
        await settle(4);
      },
      switchTo: async (next: WorkItem) => {
        await act(async () => {
          view.rerender(panelFor(next));
        });
        await settle(4);
      },
    };
  }

  /** The control named for the range — a `<details>` or the button that opens it. */
  function rangeControl(): HTMLElement {
    return screen.getByLabelText(/diff range/i);
  }

  function rangeToggle(): HTMLElement {
    const control = rangeControl();
    return control instanceof HTMLDetailsElement ? control.querySelector("summary")! : control;
  }

  /** What the closed dropdown says it is showing. */
  function rangeLabel(): string {
    return rangeToggle().textContent ?? "";
  }

  async function openRange() {
    const control = rangeControl();
    if (
      control instanceof HTMLDetailsElement
        ? control.open
        : control.getAttribute("aria-expanded") === "true"
    )
      return;
    await act(async () => {
      fireEvent.click(rangeToggle());
    });
    await settle(4);
  }

  function box(name: RegExp): HTMLInputElement {
    return screen.getByRole("checkbox", { name }) as HTMLInputElement;
  }
  const allBox = () => box(/all changes/i);
  const pendingBox = () => box(/pending/i);
  const commitBox = (subject: string) => box(new RegExp(subject));

  async function tick(checkbox: HTMLInputElement) {
    await openRange();
    await act(async () => {
      fireEvent.click(checkbox);
    });
    await settle(4);
  }

  const checked = () =>
    [pendingBox(), commitBox("Third"), commitBox("Second"), commitBox("First")].map(
      (b) => b.checked,
    );
  const disabled = (b: HTMLInputElement) => b.matches(":disabled");

  function expectLabel(expected: "all" | "pending" | { commits: number; pending: boolean }) {
    const label = rangeLabel();
    if (expected === "all") {
      expect(label).toMatch(/all/i);
      expect(label).not.toMatch(/pending|\d+ commit/i);
    } else if (expected === "pending") {
      expect(label).toMatch(/pending/i);
      expect(label).not.toMatch(/all|\d+ commit/i);
    } else {
      const { commits, pending } = expected;
      expect(label).toMatch(
        new RegExp(`\\b${commits} commit${commits === 1 ? "(?!s)" : "s"}`, "i"),
      );
      if (pending) expect(label).toMatch(/pending/i);
      else expect(label).not.toMatch(/pending/i);
      expect(label).not.toMatch(/all/i);
    }
  }

  /** The range the latest file list was asked for; undefined is All. */
  function lastListRange(getFiles: { mock: { lastCall?: unknown[] } }) {
    return getFiles.mock.lastCall?.[1];
  }

  function commitsUnavailableMessage(): HTMLElement | undefined {
    return screen
      .queryAllByText(/load/i)
      .find(
        (el) =>
          /commit/i.test(el.textContent ?? "") && /not|n't|fail|unable/i.test(el.textContent ?? ""),
      );
  }

  test("offers All, Pending and each commit newest first, and starts on All at no extra cost", async () => {
    mockCommits(async () => COMMITS);
    const getFiles = mockFiles(() => [{ path: "a.ts", changeStatus: "modified" }]);
    const getFileContent = vi
      .spyOn(authServices.workItemService, "getFileContent")
      .mockResolvedValue(FILE);

    const panel = await mount(makeWorkItem());
    expectLabel("all");
    await openRange();

    const boxes = [
      allBox(),
      pendingBox(),
      commitBox("Third"),
      commitBox("Second"),
      commitBox("First"),
    ];
    for (let i = 1; i < boxes.length; i++) {
      expect(
        boxes[i - 1].compareDocumentPosition(boxes[i]) & Node.DOCUMENT_POSITION_FOLLOWING,
      ).toBeTruthy();
    }
    expect(screen.getByRole("checkbox", { name: new RegExp(C3.slice(0, 7)) })).toBe(
      commitBox("Third"),
    );
    expect(allBox().checked).toBe(true);
    expect(checked()).toEqual([false, false, false, false]);

    await act(async () => {
      fireEvent.click(screen.getByText("a.ts"));
    });
    await settle(4);
    await panel.refresh();

    // The dropdown on its default costs nothing: one list per load, nothing
    // ranged, and the item's refresh re-pulls the commits with the files.
    expect(getFiles.mock.calls).toEqual([["wi-1"], ["wi-1"]]);
    expect(getFileContent.mock.calls.every((call) => call.length === 2)).toBe(true);
    expect(authServices.workItemService.getFileCommits).toHaveBeenCalledTimes(2);
  });

  test("keeps the selection one unbroken run from Pending through the commits", async () => {
    mockCommits(async () => COMMITS);
    const getFiles = mockFiles(() => [{ path: "a.ts", changeStatus: "modified" }]);
    await mount(makeWorkItem());

    await tick(pendingBox());
    expect(allBox().checked).toBe(false);
    expect(checked()).toEqual([true, false, false, false]);
    expectLabel("pending");
    expect(lastListRange(getFiles)).toEqual({ from: C3 });

    // Second is not next to Pending, so Third comes with it.
    await tick(commitBox("Second"));
    expect(checked()).toEqual([true, true, true, false]);
    expectLabel({ commits: 2, pending: true });
    expect(lastListRange(getFiles)).toEqual({ from: C1 });
    // Only the run's ends can come off; the interior box would split it.
    expect(disabled(commitBox("Third"))).toBe(true);
    expect(disabled(pendingBox())).toBe(false);
    expect(disabled(commitBox("Second"))).toBe(false);
    expect(disabled(commitBox("First"))).toBe(false);

    await tick(pendingBox());
    expect(checked()).toEqual([false, true, true, false]);
    expectLabel({ commits: 2, pending: false });
    expect(lastListRange(getFiles)).toEqual({ from: C1, to: C3 });
    expect(disabled(commitBox("Third"))).toBe(false);

    await tick(commitBox("Third"));
    expect(checked()).toEqual([false, false, true, false]);
    expectLabel({ commits: 1, pending: false });
    expect(lastListRange(getFiles)).toEqual({ from: C1, to: C2 });

    // Unticking the last narrower box is All again.
    await tick(commitBox("Second"));
    expect(allBox().checked).toBe(true);
    expect(checked()).toEqual([false, false, false, false]);
    expectLabel("all");
    expect(getFiles.mock.lastCall).toEqual(["wi-1"]);

    await tick(commitBox("First"));
    expect(lastListRange(getFiles)).toEqual({ from: BASE, to: C1 });
    await tick(pendingBox());
    expect(checked()).toEqual([true, true, true, true]);
    expectLabel({ commits: 3, pending: true });
    expect(lastListRange(getFiles)).toEqual({ from: BASE });
    expect(disabled(commitBox("Third"))).toBe(true);
    expect(disabled(commitBox("Second"))).toBe(true);

    // All clears every other box.
    await tick(allBox());
    expect(allBox().checked).toBe(true);
    expect(checked()).toEqual([false, false, false, false]);
    expectLabel("all");
    expect(getFiles.mock.lastCall).toEqual(["wi-1"]);
  });

  test("a chosen range drives the tree, its count and filter, and the open file's diff", async () => {
    mockCommits(async () => COMMITS);
    mockFiles((range) => {
      if (!range) {
        return [
          { path: "a.ts", changeStatus: "modified" },
          { path: "b.ts", changeStatus: "modified" },
        ];
      }
      if (range.to === C3) {
        return [
          { path: "a.ts", changeStatus: "modified" },
          { path: "b.ts", changeStatus: "none" },
        ];
      }
      return [
        { path: "a.ts", changeStatus: "none" },
        { path: "b.ts", changeStatus: "none" },
      ];
    });
    const getFileContent = vi
      .spyOn(authServices.workItemService, "getFileContent")
      .mockImplementation(async (_id: string, path: string, range?: WorktreeDiffRange) =>
        range
          ? { ...FILE, path, changeStatus: "none", diff: null }
          : { ...FILE, path, diff: "@@ -1 +1 @@\n-old b\n+new b" },
      );

    await mount(makeWorkItem());
    await act(async () => {
      fireEvent.click(screen.getByText("b.ts"));
    });
    await settle(4);
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Diff" }));
    });
    expect(screen.getByText("+new b")).toBeTruthy();
    expect(screen.getByRole("button", { name: /Changes \(2\)/ })).toBeTruthy();

    await tick(commitBox("Third"));

    expect(getFileContent).toHaveBeenLastCalledWith("wi-1", "b.ts", { from: C2, to: C3 });
    expect(screen.queryByText("+new b")).toBeNull();
    expect(screen.getByText("No changes in this file.")).toBeTruthy();
    expect(screen.getByRole("button", { name: /Changes \(1\)/ })).toBeTruthy();
    const tree = () => within(document.querySelector<HTMLElement>(".wiv2-files-tree")!);
    expect(tree().getByText("b.ts").closest("button")!.textContent).toBe("b.ts");
    expect(tree().getByText("a.ts").closest("button")!.textContent).toContain("modified");

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: /Changes \(1\)/ }));
    });
    expect(tree().getByText("a.ts")).toBeTruthy();
    expect(tree().queryByText("b.ts")).toBeNull();

    // Pending on top of Third changed nothing at all here.
    await tick(pendingBox());
    const list = document.querySelector(".wiv2-files-list")!;
    expect(list.textContent).not.toMatch(/base branch/i);
    expect(list.textContent).toMatch(/\b(no|nothing)\b/i);
    expect(list.textContent).toMatch(/select|range|commit|pending/i);
  });

  test("a file list answered for a range or item no longer chosen is never shown", async () => {
    mockCommits(async () => COMMITS);
    const list = held<WorktreeFiles>();
    vi.spyOn(authServices.workItemService, "getFiles").mockImplementation(list.impl);
    const range = (args: unknown[]) => args[1] as WorktreeDiffRange | undefined;
    const file = (path: string) => listing({ path, changeStatus: "modified" });

    const workItem = makeWorkItem();
    const panel = await mount(workItem);
    await list.answer(() => true, file("everything.ts"));
    expect(screen.getByText("everything.ts")).toBeTruthy();

    // Pending is asked for, then All before Pending answers.
    await tick(pendingBox());
    await tick(allBox());
    await list.answer((args) => range(args) === undefined, file("everything-again.ts"));
    await list.answer((args) => range(args) !== undefined, file("pending-only.ts"));
    expect(screen.queryByText("pending-only.ts")).toBeNull();
    expect(screen.getByText("everything-again.ts")).toBeTruthy();

    // A background refresh under Third is overtaken by a change to Pending + Third.
    await tick(commitBox("Third"));
    await list.answer((args) => range(args)?.to === C3, file("third-only.ts"));
    expect(screen.getByText("third-only.ts")).toBeTruthy();
    await panel.refresh();
    await tick(pendingBox());
    await list.answer(
      (args) => range(args)?.from === C2 && range(args)?.to === undefined,
      file("third-and-pending.ts"),
    );
    await list.answer((args) => range(args)?.to === C3, file("stale-refresh.ts"));
    expect(screen.queryByText("stale-refresh.ts")).toBeNull();
    expect(screen.getByText("third-and-pending.ts")).toBeTruthy();

    // The dialog moves to another item while this one's list is still out.
    await tick(pendingBox());
    await panel.switchTo(makeWorkItem({ id: "wi-2", worktreePath: "/tmp/wt-2" }));
    await list.answer((args) => args[0] === "wi-2", file("other-item.ts"));
    await list.answer((args) => args[0] === "wi-1", file("left-behind.ts"));
    expect(screen.queryByText("left-behind.ts")).toBeNull();
    expect(screen.getByText("other-item.ts")).toBeTruthy();
  });

  test("a file answered for a range no longer chosen is never shown", async () => {
    mockCommits(async () => COMMITS);
    mockFiles(() => [{ path: "a.ts", changeStatus: "modified" }]);
    const content = held<WorktreeFileContent>();
    vi.spyOn(authServices.workItemService, "getFileContent").mockImplementation(content.impl);
    const range = (args: unknown[]) => args[2] as WorktreeDiffRange | undefined;

    await mount(makeWorkItem());
    await act(async () => {
      fireEvent.click(screen.getByText("a.ts"));
    });
    await content.answer(() => true, { ...FILE, content: "the whole branch" });
    expect(screen.getByText("the whole branch")).toBeTruthy();

    await tick(pendingBox());
    await tick(allBox());
    await content.answer((args) => range(args) === undefined, {
      ...FILE,
      content: "the whole branch again",
    });
    await content.answer((args) => range(args) !== undefined, { ...FILE, content: "pending only" });

    expect(screen.queryByText("pending only")).toBeNull();
    expect(screen.getByText("the whole branch again")).toBeTruthy();
  });

  test("the range is held while a draft is open, and a save is made under it", async () => {
    mockCommits(async () => COMMITS);
    mockFiles(() => [{ path: "a.ts", changeStatus: "modified" }]);
    const getFileContent = vi
      .spyOn(authServices.workItemService, "getFileContent")
      .mockResolvedValue({ ...FILE, content: "before" });
    const save = vi
      .spyOn(authServices.workItemService, "saveFileContent")
      .mockResolvedValue({ ...FILE, changeStatus: "none", content: "after" });

    await mount(makeWorkItem({ status: WorkItemStatus.HumanFeedback }));
    await tick(commitBox("Third"));
    await act(async () => {
      fireEvent.click(screen.getByText("a.ts"));
    });
    await settle(4);
    expect(getFileContent).toHaveBeenLastCalledWith("wi-1", "a.ts", { from: C2, to: C3 });

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Edit" }));
    });
    await openRange();
    // Whatever of the dropdown is still on screen offers nothing to change.
    const boxes = screen.queryAllByRole("checkbox") as HTMLInputElement[];
    expect(boxes.every(disabled)).toBe(true);

    await act(async () => {
      fireEvent.change(screen.getByLabelText("Contents of a.ts"), { target: { value: "after" } });
    });
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Save" }));
    });
    await settle(4);

    expect(save).toHaveBeenCalledWith("wi-1", "a.ts", "after", { from: C2, to: C3 });
    expect(disabled(pendingBox())).toBe(false);
  });

  test("the commit list follows the item: vanished commits drop, gaps fill, and a new item starts on All", async () => {
    let commits = COMMITS;
    mockCommits(async () => commits);
    const getFiles = mockFiles(() => [{ path: "a.ts", changeStatus: "modified" }]);
    const panel = await mount(makeWorkItem());

    await tick(commitBox("Third"));
    await tick(commitBox("Second"));
    expectLabel({ commits: 2, pending: false });

    // Third is rewritten away.
    commits = { baseSha: BASE, commits: COMMITS.commits.slice(1) };
    await panel.refresh();
    expect(screen.queryByRole("checkbox", { name: /Third change/ })).toBeNull();
    expect(commitBox("Second").checked).toBe(true);
    expectLabel({ commits: 1, pending: false });
    expect(lastListRange(getFiles)).toEqual({ from: C1, to: C2 });

    // Third lands on top of a selection that ran from Pending into Second.
    await tick(pendingBox());
    expectLabel({ commits: 1, pending: true });
    commits = COMMITS;
    await panel.refresh();
    expect(checked()).toEqual([true, true, true, false]);
    expectLabel({ commits: 2, pending: true });
    expect(lastListRange(getFiles)).toEqual({ from: C1 });

    // Every chosen commit gone: back to All.
    await tick(pendingBox());
    commits = { baseSha: BASE, commits: [] };
    await panel.refresh();
    expectLabel("all");
    expect(getFiles.mock.lastCall).toEqual(["wi-1"]);
    // With no commits of its own, Pending is measured from the base.
    await tick(pendingBox());
    expect(lastListRange(getFiles)).toEqual({ from: BASE });

    const callsBefore = getFiles.mock.calls.length;
    await panel.switchTo(makeWorkItem({ id: "wi-2", worktreePath: "/tmp/wt-2" }));
    expectLabel("all");
    const forNewItem = getFiles.mock.calls.slice(callsBefore);
    expect(forNewItem.length).toBeGreaterThan(0);
    expect(forNewItem.every((call) => call.length === 1 && call[0] === "wi-2")).toBe(true);
  });

  test.each([
    ["the commit list fails to load", () => Promise.reject(new Error("boom"))],
    ["no merge-base resolves", async () => ({ baseSha: null, commits: [] }) as WorktreeCommits],
  ])("without a commit list only All is offered: %s", async (_case, unavailable) => {
    let available = false;
    mockCommits(() => (available ? Promise.resolve(COMMITS) : unavailable()));
    const getFiles = mockFiles(() => [{ path: "a.ts", changeStatus: "modified" }]);
    const panel = await mount(makeWorkItem());

    // The rest of the panel works as ever.
    expect(screen.getByText("a.ts")).toBeTruthy();
    expect(screen.getByRole("button", { name: /Changes \(1\)/ })).toBeTruthy();
    await openRange();
    expectLabel("all");
    expect(allBox().checked).toBe(true);
    expect(disabled(allBox())).toBe(false);
    expect(disabled(pendingBox())).toBe(true);
    expect(commitsUnavailableMessage()).toBeTruthy();

    available = true;
    await panel.refresh();
    expect(disabled(pendingBox())).toBe(false);
    expect(disabled(commitBox("Third"))).toBe(false);
    expect(commitsUnavailableMessage()).toBeUndefined();

    await tick(pendingBox());
    expect(lastListRange(getFiles)).toEqual({ from: C3 });

    // Losing the list again takes the selection back to All with it.
    available = false;
    await panel.refresh();
    expectLabel("all");
    expect(allBox().checked).toBe(true);
    expect(disabled(pendingBox())).toBe(true);
    expect(commitsUnavailableMessage()).toBeTruthy();
    expect(getFiles.mock.lastCall).toEqual(["wi-1"]);
  });
});

describe("FilesPanel on a phone", () => {
  beforeEach(() => {
    vi.stubGlobal("matchMedia", (query: string) => ({
      matches: query === "(max-width: 767px)",
      media: query,
      addEventListener: () => {},
      removeEventListener: () => {},
    }));
  });

  afterEach(() => {
    vi.unstubAllGlobals();
  });

  test("shows the list or the open file, and Back returns to the list with the file still open", async () => {
    vi.spyOn(authServices.workItemService, "getFiles").mockResolvedValue({
      worktreePath: "/tmp/wt",
      files: [{ path: "a.ts", changeStatus: "modified" }],
    });
    vi.spyOn(authServices.workItemService, "getFileContent").mockResolvedValue({
      path: "a.ts",
      changeStatus: "modified",
      content: "const a = 1;",
      diff: null,
      isBinary: false,
      imageMimeType: null,
      imageBase64: null,
    });
    await renderPanel(makeWorkItem());
    const panel = () => document.querySelector(".wiv2-files")!;
    expect(panel().classList.contains("wiv2-files--viewing")).toBe(false);

    await act(async () => {
      fireEvent.click(screen.getByText("a.ts"));
      await Promise.resolve();
    });
    expect(panel().classList.contains("wiv2-files--viewing")).toBe(true);

    fireEvent.click(screen.getByRole("button", { name: "Back to files" }));
    expect(panel().classList.contains("wiv2-files--viewing")).toBe(false);
    expect(document.querySelector(".wiv2-files-viewer-path")?.textContent).toBe("a.ts");
  });
});
