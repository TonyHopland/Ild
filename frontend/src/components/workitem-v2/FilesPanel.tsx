import { CSSProperties, ReactNode, useCallback, useEffect, useMemo, useRef, useState } from "react";
import {
  WorkItem,
  WorkItemStatus,
  WorktreeCommits,
  WorktreeFileChangeStatus,
  WorktreeFileContent,
  WorktreeFileEntry,
  WorktreeDiffRange,
} from "../../types";
import { workItemService } from "../../services/auth";
import { RestorePod, isPodLost, useRestoreNote } from "./RestorePodButton";
import { buildFileTree, FileTreeNode } from "../../utils/fileTree";
import {
  ALL_CHANGES,
  canToggle,
  DiffSelection,
  diffRangeKey,
  diffRangeOf,
  diffSelectionLabel,
  isCommitListAvailable,
  PENDING,
  reconcileDiffSelection,
  toggleDiffSelection,
} from "../../utils/diffSelection";
import { parseUnifiedDiff } from "../../utils/unifiedDiff";
import { highlightLines } from "../../utils/syntaxHighlight";
import { codeChanges } from "../../utils/codeChanges";
import { saveBlob } from "../../utils/saveBlob";
import MarkdownRenderer from "../MarkdownRenderer";
import Icon from "../Icon";
import { useIsMobile } from "../../hooks/useIsMobile";

/** A changed file is marked with a coloured dot; this is what it says in words. */
const STATUS_LABEL: Record<Exclude<WorktreeFileChangeStatus, "none">, string> = {
  added: "added",
  modified: "modified",
  deleted: "deleted",
};

/**
 * What the viewer draws. "Preview" is offered only for files that have one, so
 * the mode is not free to be anything at any time — see {@link resolveViewMode}.
 */
type ViewMode = "code" | "diff" | "preview";

const VIEW_MODE_LABEL: Record<ViewMode, string> = {
  code: "Code",
  diff: "Diff",
  preview: "Preview",
};

/** What "Preview" draws for a file — one renderer per kind. */
type PreviewKind = "markdown" | "svg";

/**
 * How a file previews, or null when it has nothing to preview as. The one
 * answer all three of its users share — the toolbar's offer, the fallback when
 * the selection moves off a previewable file, and {@link PREVIEW_RENDERER}.
 */
function previewKindOf(path: string): PreviewKind | null {
  const lower = path.toLowerCase();
  if (lower.endsWith(".md") || lower.endsWith(".markdown")) return "markdown";
  if (lower.endsWith(".svg")) return "svg";
  return null;
}

/**
 * What each kind draws. Keyed by the kind rather than picked out by a chain of
 * ifs, so the two halves of adding a previewable suffix stay tied together: a
 * kind named above with nothing to draw it does not compile, where a chain
 * would silently hand the new file to whichever renderer sat at the end of it.
 */
const PREVIEW_RENDERER: Record<PreviewKind, (content: string, path: string) => ReactNode> = {
  markdown: (content) => (
    <div className="wiv2-file-markdown">
      <MarkdownRenderer content={content} />
    </div>
  ),
  svg: (content, path) => <SvgView svg={content} path={path} />,
};

/** Quiet period that folds a burst of work item updates into one reload. */
export const FILES_REFRESH_DEBOUNCE_MS = 500;

/**
 * What makes the panel's contents a different thing to load: another work item,
 * or the same one on another worktree. The dialog keys the panel by it, so each
 * gets a fresh instance and nothing one started can reach the next.
 */
export function workItemKey(workItem: WorkItem): string {
  return `${workItem.id}:${workItem.worktreePath ?? ""}`;
}

/**
 * The editing half of the viewer's state, passed as one thing so the read-only
 * viewer keeps a signature about the file it draws rather than about the editor
 * it may put over it. A null `draft` is the read-only case.
 */
type EditorState = {
  draft: string | null;
  onChange: (next: string) => void;
  saving: boolean;
};

/**
 * Whether the worktree has one writer at the moment. Only while the run waits
 * on a human does it: at any other time its agent is working in there, and an
 * edit saved over what it is doing is a conflict neither side can see. Editing
 * is offered then and not otherwise, which is the whole of how the two are kept
 * apart — the server draws the same line, so this is the offer rather than the
 * enforcement.
 */
function isWorktreeIdle(workItem: WorkItem): boolean {
  return workItem.status === WorkItemStatus.HumanFeedback;
}

/**
 * Whether the open file is one that can be edited at all. Only text the server
 * actually handed over qualifies, and only under the code view: a binary, an
 * inlined image and a file deleted on the branch all arrive with no `content`,
 * so the one test covers every case the viewer already draws something else
 * for. Whether *now* is a moment to edit it is {@link isWorktreeIdle}.
 */
function isEditable(content: WorktreeFileContent | null, mode: ViewMode): boolean {
  return mode === "code" && content !== null && !content.isBinary && content.content !== null;
}

/** The modes the toolbar offers for a file: Preview joins them where one exists. */
function offeredViewModes(path: string): ViewMode[] {
  return previewKindOf(path) ? ["code", "diff", "preview"] : ["code", "diff"];
}

/**
 * The mode the viewer actually renders in. The chosen mode is kept as the user
 * clicks through files — a reviewer reading diffs wants the next file's diff
 * too — but "Preview" only exists for some of them, so selecting a file without
 * one falls back to Code without discarding the choice: the next previewable
 * file previews again.
 */
function resolveViewMode(mode: ViewMode, path: string | null): ViewMode {
  if (mode === "preview" && !(path && previewKindOf(path))) return "code";
  return mode;
}

/**
 * Files tab: a Visual-Studio-style explorer with a file tree on the left and a
 * read-only viewer on the right. The tree toggles between every file ("All")
 * and only files that differ from the base branch ("Changes", PR style); the
 * viewer toggles between the full file ("Code"), its unified diff ("Diff") and,
 * for markdown and SVG, the rendered result ("Preview").
 */
export default function FilesPanel({ workItem }: { workItem: WorkItem }) {
  const [files, setFiles] = useState<WorktreeFileEntry[]>([]);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [podLost, setPodLost] = useState(false);
  const restore = useRestoreNote();
  const [changesOnly, setChangesOnly] = useState(false);
  // Folder expansion defaults differ by scope: the "All files" view starts
  // collapsed (VS-style), while the "Changes" view starts expanded (PR-style).
  // This set holds the folders the user has flipped away from the current
  // view's default; it survives the background refreshes below (so manual
  // choices and newly appearing folders behave) and is reset when the scope
  // changes. A folder is therefore open when its presence in the set differs
  // from the view's default-open state.
  const [toggledFolders, setToggledFolders] = useState<Set<string>>(new Set());

  const [selectedPath, setSelectedPath] = useState<string | null>(null);
  const selectedPathRef = useRef<string | null>(null);
  const [content, setContent] = useState<WorktreeFileContent | null>(null);
  const [contentLoading, setContentLoading] = useState(false);
  const [contentError, setContentError] = useState<string | null>(null);
  const [viewMode, setViewMode] = useState<ViewMode>("code");
  // The text being edited, or null when the viewer is read-only. Holding the
  // draft rather than an `editing` flag keeps "what the user typed" and "are we
  // editing" from ever disagreeing, and makes Cancel a single discard.
  const [draft, setDraft] = useState<string | null>(null);
  // Which file has a save in flight, rather than that one does: the tree stays
  // clickable, so a save left behind on the file the user moved off must not
  // reach the editor they open on the next one.
  const [savingPath, setSavingPath] = useState<string | null>(null);
  const [saveError, setSaveError] = useState<string | null>(null);
  // Every download still running, by path. Each is added by its own click and
  // removed only by its own request, so no download can hold or free another
  // file's button, and one the user asked for still saves after they move on.
  const [downloading, setDownloading] = useState<ReadonlySet<string>>(new Set());
  const [downloadError, setDownloadError] = useState<string | null>(null);
  // Long lines wrap instead of scrolling sideways, when the reader asks.
  const [wrap, setWrap] = useState(false);
  // A phone shows the list or the open file, not both: picking a file shows
  // it, and Back returns to the list without closing it, so a draft survives.
  const isMobile = useIsMobile();
  const [showingFile, setShowingFile] = useState(false);

  const [selection, setSelection] = useState<DiffSelection>(ALL_CHANGES);
  const [commits, setCommits] = useState<WorktreeCommits | null>(null);
  const [commitsFailed, setCommitsFailed] = useState(false);
  const range = diffRangeOf(selection, commits);
  const rangeKey = diffRangeKey(range);

  // The first load shows the loading state; the background refreshes after it are silent.
  const loadedRef = useRef(false);
  // A save answered after the dialog moved on to another item starts no more reads.
  const mountedRef = useRef(true);
  // The range the panel is loaded for; an answer read under any other is dropped.
  const activeRangeRef = useRef<{ key: string; range?: WorktreeDiffRange }>({ key: "" });
  // The range the open file's status and diff were read under.
  const contentRangeKeyRef = useRef("");
  // Only the newest request of each kind may land; each counts its own. A save
  // counts as the open file's newest read, so no read started before it undoes it.
  const listRequestRef = useRef(0);
  const commitsRequestRef = useRef(0);
  const contentRequestRef = useRef(0);

  const refresh = useCallback(
    async (showLoading: boolean) => {
      const request = ++listRequestRef.current;
      if (!workItem.worktreePath) {
        setFiles([]);
        return;
      }
      const { range } = activeRangeRef.current;
      if (showLoading) setLoading(true);
      setError(null);
      setPodLost(false);
      try {
        const result = await restore.read(() =>
          range
            ? workItemService.getFiles(workItem.id, range)
            : workItemService.getFiles(workItem.id),
        );
        if (listRequestRef.current !== request) return;
        setFiles(Array.isArray(result?.files) ? result.files : []);
      } catch (e) {
        if (listRequestRef.current !== request) return;
        setError((e as { message?: string })?.message ?? "Failed to load files.");
        setPodLost(isPodLost(e));
        setFiles([]);
      } finally {
        if (listRequestRef.current === request) setLoading(false);
      }
    },
    [workItem.id, workItem.worktreePath, restore.read],
  );

  const loadCommits = useCallback(async () => {
    const request = ++commitsRequestRef.current;
    if (!workItem.worktreePath) return;
    let list: WorktreeCommits | null;
    try {
      list = await workItemService.getFileCommits(workItem.id);
    } catch {
      // Shown as the dropdown's own notice; All needs no list and goes on working.
      list = null;
    }
    if (commitsRequestRef.current !== request) return;
    setCommits(list);
    setCommitsFailed(list === null);
    setSelection((prev) => reconcileDiffSelection(prev, list));
  }, [workItem.id, workItem.worktreePath]);

  const loadContent = useCallback(
    async (path: string, showLoading: boolean) => {
      const request = ++contentRequestRef.current;
      const { key: rangeKey, range } = activeRangeRef.current;
      const isCurrent = () => contentRequestRef.current === request;
      setContentError(null);
      if (showLoading) {
        setContent(null);
        setContentLoading(true);
      }
      try {
        const result = await (range
          ? workItemService.getFileContent(workItem.id, path, range)
          : workItemService.getFileContent(workItem.id, path));
        if (!isCurrent()) return;
        setContent(result);
        contentRangeKeyRef.current = rangeKey;
      } catch (e) {
        if (!isCurrent()) return;
        setContentError((e as { message?: string })?.message ?? "Failed to load file.");
      } finally {
        if (isCurrent()) setContentLoading(false);
      }
    },
    [workItem.id],
  );

  useEffect(() => {
    mountedRef.current = true;
    return () => {
      mountedRef.current = false;
    };
  }, []);

  // The parent refetches the work item every time the run advances and passes
  // down a fresh object, so re-pull the file list, the commits and the open
  // file when a field that moves with the run changes (status, run, current
  // node) rather than on every new object, and debounced so a burst of run
  // events costs one reload. The first load runs at once.
  const { id: workItemId, worktreePath, status, currentLoopRunId, currentNodeLabel } = workItem;
  const draftRef = useRef(draft);
  draftRef.current = draft;
  const loadedKeyRef = useRef<string | null>(null);
  const key = useMemo(
    () => JSON.stringify([workItemId, worktreePath, status, currentLoopRunId, currentNodeLabel]),
    [workItemId, worktreePath, status, currentLoopRunId, currentNodeLabel],
  );
  useEffect(() => {
    // Nothing moved since the last load: React's dev-only double mount lands here,
    // and so does a state that returns to the last loaded one within the debounce.
    if (loadedKeyRef.current === key) return;
    const run = () => {
      loadedKeyRef.current = key;
      void refresh(!loadedRef.current);
      loadedRef.current = true;
      void loadCommits();
      // An open editor holds text that exists nowhere else yet, so the silent
      // re-pull that keeps the viewer current is exactly what would destroy it.
      // The tree still refreshes above; only the open file is left alone.
      if (selectedPathRef.current && draftRef.current === null) {
        void loadContent(selectedPathRef.current, false);
      }
    };
    if (!loadedRef.current) {
      run();
      return;
    }
    const timer = setTimeout(run, FILES_REFRESH_DEBOUNCE_MS);
    return () => clearTimeout(timer);
  }, [key, refresh, loadCommits, loadContent]);

  // Keyed on the range, not the selection: a refresh that keeps the range must cost no extra read.
  useEffect(() => {
    if (activeRangeRef.current.key === rangeKey) return;
    activeRangeRef.current = { key: rangeKey, range };
    void refresh(true);
    if (selectedPathRef.current && draft === null) {
      void loadContent(selectedPathRef.current, true);
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [rangeKey]);

  const changedCount = useMemo(
    () => files.filter((f) => f.changeStatus !== "none").length,
    [files],
  );

  const visibleFiles = useMemo(
    () => (changesOnly ? files.filter((f) => f.changeStatus !== "none") : files),
    [files, changesOnly],
  );

  const tree = useMemo(() => buildFileTree(visibleFiles), [visibleFiles]);

  const selectFile = useCallback(
    (path: string) => {
      setSelectedPath(path);
      selectedPathRef.current = path;
      setShowingFile(true);
      setDraft(null);
      setSaveError(null);
      setDownloadError(null);
      void loadContent(path, true);
    },
    [loadContent],
  );

  const save = useCallback(async () => {
    if (draft === null || !selectedPath) return;
    const { key: rangeKey, range } = activeRangeRef.current;
    setSavingPath(selectedPath);
    setSaveError(null);
    try {
      // The save answers with the file as it now stands, so the viewer's status
      // and diff come from the write itself; the list is re-pulled alongside it
      // for the tree badge the same write may have just changed.
      const saved = await (range
        ? workItemService.saveFileContent(workItem.id, selectedPath, draft, range)
        : workItemService.saveFileContent(workItem.id, selectedPath, draft));
      if (!mountedRef.current) return;
      // The badge on the file just written has to catch up even if the user
      // has moved off it, so the list refreshes before the narrower guard.
      void refresh(false);
      if (selectedPathRef.current !== selectedPath) return;
      setDraft(null);
      // The write landed either way; only its description can be of a range left since.
      if (activeRangeRef.current.key === rangeKey) {
        ++contentRequestRef.current;
        setContent(saved);
        contentRangeKeyRef.current = rangeKey;
      } else {
        void loadContent(selectedPath, false);
      }
    } catch (e) {
      if (selectedPathRef.current !== selectedPath) return;
      setSaveError((e as { message?: string })?.message ?? "Failed to save file.");
    } finally {
      setSavingPath((current) => (current === selectedPath ? null : current));
    }
  }, [draft, selectedPath, workItem.id, refresh, loadContent]);

  const download = useCallback(async () => {
    if (!selectedPath) return;
    const path = selectedPath;
    setDownloading((prev) => new Set(prev).add(path));
    setDownloadError(null);
    try {
      const blob = await workItemService.downloadFile(workItem.id, path);
      saveBlob(blob, path.slice(path.lastIndexOf("/") + 1));
    } catch (e) {
      if (selectedPathRef.current !== path) return;
      setDownloadError((e as { message?: string })?.message ?? "Failed to download file.");
    } finally {
      setDownloading((prev) => {
        const next = new Set(prev);
        next.delete(path);
        return next;
      });
    }
  }, [selectedPath, workItem.id]);

  const toggleFolder = useCallback((path: string) => {
    setToggledFolders((prev) => {
      const next = new Set(prev);
      if (next.has(path)) next.delete(path);
      else next.add(path);
      return next;
    });
  }, []);

  // Switching scope resets folders to that view's default expansion.
  const selectScope = useCallback(
    (next: boolean) => {
      if (next === changesOnly) return;
      setChangesOnly(next);
      setToggledFolders(new Set());
    },
    [changesOnly],
  );

  // A folder is open when its toggled state differs from the view's default:
  // collapsed by default for "All files", expanded by default for "Changes".
  const isFolderExpanded = useCallback(
    (path: string) => changesOnly !== toggledFolders.has(path),
    [changesOnly, toggledFolders],
  );

  const mode = resolveViewMode(viewMode, selectedPath);
  const idle = isWorktreeIdle(workItem);
  const editable = idle && isEditable(content, mode) && !contentLoading && !contentError;
  const saving = savingPath !== null && savingPath === selectedPath;
  // A deleted file still has a diff to show, but nothing on disk to save.
  const downloadable =
    selectedPath !== null &&
    content !== null &&
    !contentLoading &&
    !contentError &&
    content.changeStatus !== "deleted";
  const downloadingThis = selectedPath !== null && downloading.has(selectedPath);

  if (!workItem.worktreePath) {
    return (
      <div className="wiv2-empty">
        No worktree — the file explorer is only available for items with an active worktree.
      </div>
    );
  }

  const renderNodes = (nodes: FileTreeNode[], depth: number): React.ReactNode =>
    nodes.map((node) => {
      const indent = { paddingLeft: `${depth * 0.85 + 0.5}rem` };
      if (node.type === "folder") {
        const isExpanded = isFolderExpanded(node.path);
        return (
          <div key={`d:${node.path}`}>
            <button
              type="button"
              className="wiv2-file-row wiv2-file-folder"
              style={indent}
              onClick={() => toggleFolder(node.path)}
              aria-expanded={isExpanded}
            >
              <span className="wiv2-file-caret" aria-hidden="true">
                <Icon
                  name="chevron"
                  size={12}
                  className={`wiv2-chevron ${isExpanded ? "wiv2-chevron-open" : ""}`}
                />
              </span>
              <span className="wiv2-file-name" title={node.name}>
                {node.name}
              </span>
            </button>
            {isExpanded && renderNodes(node.children, depth + 1)}
          </div>
        );
      }
      const status = node.changeStatus ?? "none";
      return (
        <button
          key={`f:${node.path}`}
          type="button"
          className={`wiv2-file-row wiv2-file-leaf${
            selectedPath === node.path ? " wiv2-file-selected" : ""
          }`}
          style={indent}
          onClick={() => selectFile(node.path)}
        >
          {/* An empty caret slot, so file names line up with folder names. */}
          <span className="wiv2-file-caret" aria-hidden="true" />
          <span className="wiv2-file-name" title={node.name}>
            {node.name}
          </span>
          {status !== "none" && (
            <span
              className={`wiv2-file-badge wiv2-file-badge-${status}`}
              title={STATUS_LABEL[status]}
            >
              <span className="sr-only">{STATUS_LABEL[status]}</span>
            </span>
          )}
        </button>
      );
    });

  return (
    <div className={`wiv2-files${isMobile && showingFile ? " wiv2-files--viewing" : ""}`}>
      <div className="wiv2-files-tree">
        <div className="wiv2-files-toolbar">
          <div className="wiv2-toggle-group" role="group" aria-label="File scope">
            <button
              type="button"
              className={`wiv2-toggle${!changesOnly ? " wiv2-toggle-active" : ""}`}
              onClick={() => selectScope(false)}
              aria-pressed={!changesOnly}
            >
              All files
            </button>
            <button
              type="button"
              className={`wiv2-toggle${changesOnly ? " wiv2-toggle-active" : ""}`}
              onClick={() => selectScope(true)}
              aria-pressed={changesOnly}
            >
              Changes{changedCount > 0 ? ` (${changedCount})` : ""}
            </button>
          </div>
          <DiffRangePicker
            selection={selection}
            commits={commits}
            failed={commitsFailed}
            locked={draft !== null}
            onChange={setSelection}
          />
        </div>
        <div className="wiv2-files-list">
          {loading && <div className="wiv2-empty">Loading files…</div>}
          {error && <div className="preview-message preview-error">{error}</div>}
          <RestorePod
            workItemId={workItem.id}
            lost={error !== null && podLost}
            restore={restore}
            reload={() => {
              void refresh(true);
              void loadCommits();
            }}
          />
          {!loading && !error && visibleFiles.length === 0 && (
            <div className="wiv2-empty">
              {!changesOnly
                ? "No files in this worktree."
                : range === undefined
                  ? "No files differ from the base branch."
                  : "The selected range changed no files."}
            </div>
          )}
          {!loading && !error && renderNodes(tree, 0)}
        </div>
      </div>

      <div className="wiv2-files-viewer">
        <div className="wiv2-files-toolbar">
          {isMobile && (
            <button
              type="button"
              className="btn btn-ghost btn-icon wiv2-files-back"
              aria-label="Back to files"
              onClick={() => setShowingFile(false)}
            >
              <Icon name="back" />
            </button>
          )}
          <span className="wiv2-files-viewer-path" title={selectedPath ?? "No file selected"}>
            {selectedPath ?? "No file selected"}
          </span>
          {/* The mode buttons lock while the editor is open: leaving the code
              view mid-edit would hide the draft behind a pane that cannot show
              it, so the user finishes or discards first. */}
          {selectedPath && (
            <div className="wiv2-toggle-group" role="group" aria-label="Viewer mode">
              {offeredViewModes(selectedPath).map((option) => (
                <button
                  key={option}
                  type="button"
                  className={`wiv2-toggle${mode === option ? " wiv2-toggle-active" : ""}`}
                  onClick={() => setViewMode(option)}
                  aria-pressed={mode === option}
                  disabled={draft !== null}
                >
                  {VIEW_MODE_LABEL[option]}
                </button>
              ))}
            </div>
          )}
          {selectedPath && draft === null && (
            <label className="wiv2-files-wrap">
              <input type="checkbox" checked={wrap} onChange={(e) => setWrap(e.target.checked)} />
              Wrap
            </label>
          )}
          {draft !== null ? (
            <>
              <button
                type="button"
                className="btn btn-sm btn-primary wiv2-files-edit wiv2-files-edit-primary"
                onClick={() => void save()}
                disabled={saving || !idle}
              >
                {saving ? "Saving…" : "Save"}
              </button>
              <button
                type="button"
                className="btn btn-sm btn-ghost wiv2-files-edit"
                onClick={() => {
                  setDraft(null);
                  setSaveError(null);
                  // The range can move under a draft when the commit list does.
                  if (selectedPath && contentRangeKeyRef.current !== activeRangeRef.current.key) {
                    void loadContent(selectedPath, true);
                  }
                }}
                disabled={saving}
              >
                Cancel
              </button>
            </>
          ) : (
            editable && (
              <button
                type="button"
                className="btn btn-sm btn-ghost wiv2-files-edit"
                onClick={() => setDraft(content?.content ?? "")}
              >
                Edit
              </button>
            )
          )}
          {/* What is saved is the file on disk, so it is withheld while a draft
              says otherwise. */}
          {downloadable && (
            <button
              type="button"
              className="btn btn-sm btn-ghost wiv2-files-edit"
              onClick={() => void download()}
              disabled={draft !== null || downloadingThis}
            >
              Download
            </button>
          )}
        </div>
        {/* The run can pick back up while the editor is open. The draft is the
            only copy of what the user typed, so it stays on screen with Save
            withdrawn rather than being discarded out from under them. */}
        {draft !== null && !idle && (
          <div className="preview-message">
            The run has started again, so this edit can no longer be saved — the agent is working in
            these files now.
          </div>
        )}
        {saveError && <div className="preview-message preview-error">{saveError}</div>}
        {downloadError && <div className="preview-message preview-error">{downloadError}</div>}
        <div className={`wiv2-files-content${wrap ? " wiv2-files-content-wrap" : ""}`}>
          <FileViewer
            selectedPath={selectedPath}
            content={content}
            loading={contentLoading}
            error={contentError}
            mode={mode}
            editor={{ draft, onChange: setDraft, saving }}
          />
        </div>
      </div>
    </div>
  );
}

/**
 * The tree's range dropdown: All, Pending, then the branch's commits newest
 * first, each a checkbox over one unbroken run (see {@link toggleDiffSelection}).
 * Without a usable commit list only All is offered, and the list says why.
 */
function DiffRangePicker({
  selection,
  commits,
  failed,
  locked,
  onChange,
}: {
  selection: DiffSelection;
  commits: WorktreeCommits | null;
  failed: boolean;
  locked: boolean;
  onChange: (next: DiffSelection) => void;
}) {
  const available = isCommitListAvailable(commits);
  const option = (item: string, label: ReactNode, title?: string) => (
    <label key={item} className="wiv2-range-option" title={title}>
      <input
        type="checkbox"
        checked={
          selection.kind === "some" &&
          (item === PENDING ? selection.pending : selection.commits.includes(item))
        }
        disabled={locked || !canToggle(selection, item, commits)}
        onChange={() => available && onChange(toggleDiffSelection(selection, item, commits))}
      />
      {label}
    </label>
  );
  return (
    <details className="wiv2-range" aria-label="Diff range">
      <summary
        className="wiv2-range-summary"
        aria-disabled={locked}
        onClick={(e) => {
          if (locked && !e.currentTarget.parentElement?.hasAttribute("open")) e.preventDefault();
        }}
      >
        {diffSelectionLabel(selection)}
      </summary>
      <div className="wiv2-range-menu">
        <label className="wiv2-range-option">
          <input
            type="checkbox"
            checked={selection.kind === "all"}
            disabled={locked}
            onChange={() => onChange(ALL_CHANGES)}
          />
          All changes
        </label>
        {option(PENDING, "Pending changes")}
        {available &&
          commits.commits.map((commit) =>
            option(
              commit.sha,
              <>
                <code className="wiv2-range-sha">{commit.sha.slice(0, 7)}</code>
                <span className="wiv2-range-subject" title={commit.subject}>
                  {commit.subject}
                </span>
              </>,
              commit.subject,
            ),
          )}
        {(failed || (commits !== null && !available)) && (
          <div className="wiv2-range-note">
            Commits could not be loaded, so only All changes can be shown.
          </div>
        )}
      </div>
    </details>
  );
}

function FileViewer({
  selectedPath,
  content,
  loading,
  error,
  mode,
  editor,
}: {
  selectedPath: string | null;
  content: WorktreeFileContent | null;
  loading: boolean;
  error: string | null;
  mode: ViewMode;
  editor: EditorState;
}) {
  if (!selectedPath) {
    return <div className="wiv2-empty">Select a file to view its contents.</div>;
  }
  if (loading) {
    return <div className="wiv2-empty">Loading…</div>;
  }
  if (error) {
    return <div className="preview-message preview-error">{error}</div>;
  }
  if (!content) {
    return <div className="wiv2-empty">No content.</div>;
  }

  if (mode === "diff") {
    if (!content.diff) {
      return <div className="wiv2-empty">No changes in this file.</div>;
    }
    return <DiffView diff={content.diff} />;
  }

  if (content.imageMimeType && content.imageBase64) {
    return (
      <ImageView
        mimeType={content.imageMimeType}
        base64={content.imageBase64}
        path={content.path}
      />
    );
  }
  if (content.isBinary) {
    return <div className="wiv2-empty">Binary file — preview not available.</div>;
  }

  // Preview ranks below the guards above rather than over them: a file the
  // server could not hand over as text has nothing to render as a document,
  // whatever its name ends in. An empty markdown file does — it previews as an
  // empty document rather than falling through to the code view, which would
  // leave the toolbar claiming Preview over a pane showing something else.
  const previewKind = mode === "preview" ? previewKindOf(content.path) : null;
  if (previewKind && content.content !== null) {
    return PREVIEW_RENDERER[previewKind](content.content, content.path);
  }

  if (content.content === null) {
    return <div className="wiv2-empty">This file has no content to display.</div>;
  }
  if (editor.draft !== null) {
    return (
      <CodeEditor
        value={editor.draft}
        onChange={editor.onChange}
        path={content.path}
        readOnly={editor.saving}
      />
    );
  }
  return <CodeView code={content.content} path={content.path} diff={content.diff} />;
}

/**
 * An image file drawn from the bytes the content response already carried, as a
 * data URL — the file endpoint is bearer-authenticated, so a `src` pointing back
 * at it would be fetched by the browser without the token.
 */
function ImageView({ mimeType, base64, path }: { mimeType: string; base64: string; path: string }) {
  return (
    <div className="wiv2-file-image">
      <img src={`data:${mimeType};base64,${base64}`} alt={`Contents of image file ${path}`} />
    </div>
  );
}

/**
 * An SVG drawn as a picture rather than as markup. Worktree SVG is untrusted —
 * the server hands it back as text and never as an inline image, so the markup
 * arrives here unexecuted — and an `<img>` keeps it that way: a document loaded
 * through one is script-inert, where an inline `<svg>` element or
 * `dangerouslySetInnerHTML` would run whatever the file happened to carry. The
 * text is percent-encoded into the data URL rather than base64'd, so non-ASCII
 * markup survives (`btoa` throws on it), with a charset saying what bytes those
 * escapes stand for.
 *
 * Neither way this can end up drawing nothing is left silent: an empty file
 * says so instead of showing a broken image, and markup the browser will not
 * parse says so instead of leaving a blank pane under a toolbar claiming
 * Preview.
 */
function SvgView({ svg, path }: { svg: string; path: string }) {
  const src = useMemo(() => `data:image/svg+xml;charset=utf-8,${encodeURIComponent(svg)}`, [svg]);
  // What the browser refused, rather than that it refused: a background refresh
  // swaps corrected bytes in under a viewer that stays mounted, and comparing
  // against the current markup draws the replacement on that same render — a
  // flag cleared after the fact would show the stale failure for a frame first.
  const [failedSrc, setFailedSrc] = useState<string | null>(null);

  if (svg.trim() === "") {
    return <div className="wiv2-empty">This file is empty — there is nothing to draw.</div>;
  }
  if (failedSrc === src) {
    return <div className="wiv2-empty">This file could not be drawn as an image.</div>;
  }
  return (
    <div className="wiv2-file-image wiv2-file-svg">
      <img
        src={src}
        alt={`Rendered contents of SVG file ${path}`}
        onError={() => setFailedSrc(src)}
      />
    </div>
  );
}

/**
 * The file itself, numbered and syntax-coloured. {@link highlightLines} decides
 * the language from the path and hands back one token list per line — a single
 * unclassified token for a file it has no grammar for, so an unknown extension
 * renders exactly as it always has, as bare text inside the line box. The lines
 * `diff` changed are marked, as {@link codeChanges} places them.
 */
function CodeView({ code, path, diff }: { code: string; path: string; diff: string | null }) {
  const lines = useMemo(() => highlightLines(code, path), [code, path]);
  const { added, removed, outdated } = useMemo(() => codeChanges(code, diff), [code, diff]);
  const lineClass = (number: number) => {
    let name = "wiv2-code-line";
    if (added.has(number)) name += " wiv2-code-added";
    if (removed.has(number)) name += " wiv2-code-removed-above";
    if (number === lines.length && removed.has(number + 1)) name += " wiv2-code-removed-below";
    return name;
  };
  return (
    <>
      {outdated && (
        <div className="preview-message">
          The file has changed since the selected commits, so changes are not highlighted.
        </div>
      )}
      <pre className="wiv2-code">
        {lines.map((tokens, i) => (
          <div key={i} className={lineClass(i + 1)}>
            <span className="wiv2-code-gutter">{i + 1}</span>
            <span className="wiv2-code-text">
              {tokens.map((token, j) =>
                token.className ? (
                  <span key={j} className={token.className}>
                    {token.text}
                  </span>
                ) : (
                  token.text
                ),
              )}
            </span>
          </div>
        ))}
      </pre>
    </>
  );
}

/**
 * The file open for editing: a plain, uncoloured textarea beside its line
 * numbers. It never wraps, so one number per line stays level with its text.
 */
function CodeEditor({
  value,
  onChange,
  path,
  readOnly,
}: {
  value: string;
  onChange: (next: string) => void;
  path: string;
  readOnly: boolean;
}) {
  const textRef = useRef<HTMLTextAreaElement>(null);
  const gutterRef = useRef<HTMLDivElement>(null);
  const numbersRef = useRef<HTMLDivElement>(null);
  // The gutter lies over the textarea, so it has to end above a horizontal scrollbar
  // that takes up height; the scrollbar coming or going resizes the textarea's content.
  useEffect(() => {
    const text = textRef.current!;
    const observer = new ResizeObserver(() => {
      gutterRef.current!.style.bottom = `${text.offsetHeight - text.clientHeight}px`;
    });
    observer.observe(text);
    return () => observer.disconnect();
  }, []);
  // Counted as the textarea does: a trailing newline opens one more, empty line.
  const lineCount = useMemo(() => value.split("\n").length, [value]);
  const numbers = useMemo(
    () => Array.from({ length: lineCount }, (_, i) => i + 1).join("\n"),
    [lineCount],
  );
  return (
    <div className="wiv2-code-editor">
      <div ref={gutterRef} className="wiv2-code-editor-gutter" aria-hidden="true">
        <div ref={numbersRef}>{numbers}</div>
      </div>
      <textarea
        ref={textRef}
        className="wiv2-code-editor-text"
        value={value}
        onChange={(e) => onChange(e.target.value)}
        // Moved rather than scrolled: the gutter's own scroll range need not reach
        // as far as the textarea's.
        onScroll={(e) => {
          numbersRef.current!.style.transform = `translateY(${-e.currentTarget.scrollTop}px)`;
        }}
        readOnly={readOnly}
        spellCheck={false}
        aria-label={`Contents of ${path}`}
      />
    </div>
  );
}

/**
 * The server's unified diff for one file, shaded in two tiers: a changed line
 * lightly, so the changed region stays visible in context, and the words that
 * actually differ from its counterpart strongly, wherever
 * {@link parseUnifiedDiff} could pair a removed line with the added one that
 * replaced it. Same two-tier treatment the Loop Editor's save-time review gives
 * its own diff, over a patch git produced rather than one computed here.
 *
 * Each line is numbered in the original and the current file, in two gutter
 * columns sized to the widest number in the patch so every row's text starts
 * in the same place.
 */
function DiffView({ diff }: { diff: string }) {
  const { rows, gutterDigits } = useMemo(() => {
    // The patch preamble (diff --git, index, ---/+++) only repeats the file name
    // already in the toolbar; the view starts at the first hunk.
    const all = parseUnifiedDiff(diff);
    const firstHunk = all.findIndex((row) => row.kind === "hunk");
    const parsed = firstHunk > 0 ? all.slice(firstHunk) : all;
    const widest = parsed.reduce(
      (max, row) => Math.max(max, row.oldLine ?? 0, row.newLine ?? 0),
      0,
    );
    return { rows: parsed, gutterDigits: String(widest).length };
  }, [diff]);
  return (
    <pre
      className="wiv2-diff"
      style={{ "--wiv2-diff-gutter-digits": gutterDigits } as CSSProperties}
    >
      {rows.map((row, i) => (
        <div key={i} className={`wiv2-diff-line wiv2-diff-${row.kind}`}>
          <span className="wiv2-diff-gutter">{row.oldLine}</span>
          <span className="wiv2-diff-gutter">{row.newLine}</span>
          <span className="wiv2-diff-text">
            {row.segments ? (
              <>
                {/* The marker stays outside the segments so it never reads as a
                    changed word, and the line still copies as raw patch text. */}
                {row.text.slice(0, 1)}
                {row.segments.map((segment, segIdx) => (
                  <span
                    key={segIdx}
                    className={segment.changed ? `wiv2-diff-seg-${row.kind}` : undefined}
                  >
                    {segment.text}
                  </span>
                ))}
              </>
            ) : row.text.length === 0 ? (
              " "
            ) : (
              row.text
            )}
          </span>
        </div>
      ))}
    </pre>
  );
}
