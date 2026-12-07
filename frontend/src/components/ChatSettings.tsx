import { useEffect, useRef, useState } from "react";
import { workItemService } from "../services/auth";
import type { ChatControlLevel, ChatControlledItem, WorkItem } from "../types";

// The tool catalog (read/write/execute/ild/repositories). `ild` is the only default-on
// entry; the backend re-normalizes the selection against the provider type.
export const TOOL_OPTIONS: { key: string; label: string; defaultOn: boolean }[] = [
  { key: "ild", label: "ILD features", defaultOn: true },
  { key: "read", label: "Read", defaultOn: false },
  { key: "write", label: "Write", defaultOn: false },
  { key: "execute", label: "Execute", defaultOn: false },
  // Chat-only; works through the ild tool, so it needs "ILD features".
  { key: "repositories", label: "Repositories", defaultOn: false },
];

export const DEFAULT_TOOLS = (): Set<string> =>
  new Set(TOOL_OPTIONS.filter((t) => t.defaultOn).map((t) => t.key));

/** `tools` with `key` switched, dropping Repositories along with ILD features, which it works through. */
export function toggledTools(tools: ReadonlySet<string>, key: string): Set<string> {
  const next = new Set(tools);
  if (next.has(key)) next.delete(key);
  else next.add(key);
  if (key === "ild" && !next.has("ild")) next.delete("repositories");
  return next;
}

const LEVELS: { level: ChatControlLevel; label: string; hint: string }[] = [
  {
    level: "CreateAndPropose",
    label: "Create and propose",
    hint: "Propose edits to work items.",
  },
  {
    level: "OwnAndSelected",
    label: "Full control: own and selected",
    hint: "Start, queue, reorder, answer, pause, resume, stop and merge, for the work items this chat created and the ones on its list below. An empty list means its own only.",
  },
  { level: "All", label: "Full control: all", hint: "The same, for every work item." },
];

const BADGES: Partial<Record<ChatControlLevel, { text: string; title: string }>> = {
  OwnAndSelected: {
    text: "Control: own + listed",
    title: "Full control of the work items this chat created and the ones on its list",
  },
  All: { text: "Control: all", title: "Full control of every work item" },
};

/** The level of a chat that holds control, for its header and its row in the list; nothing at level 1. */
export function ControlBadge({ level }: { level: ChatControlLevel | undefined | null }) {
  const badge = level ? BADGES[level] : undefined;
  if (!badge) return null;
  return (
    <span className="chat-control-badge" title={badge.title} data-level={level}>
      {badge.text}
    </span>
  );
}

const SEARCH_DEBOUNCE_MS = 250;
const SEARCH_TAKE = 20;

/**
 * Finds work items by id or title one page at a time, so an instance with many of them is never
 * loaded whole. Picking one hands it to `onPick`; the ones in `exclude` are not offered.
 */
function WorkItemPicker({
  exclude,
  onPick,
  disabled,
  label = "Search work items to add",
}: {
  exclude: ReadonlySet<string>;
  label?: string;
  onPick: (item: WorkItem) => void;
  disabled: boolean;
}) {
  const [query, setQuery] = useState("");
  const [results, setResults] = useState<WorkItem[]>([]);
  const [failed, setFailed] = useState(false);
  // Whether the shown results answer the query as typed, rather than an earlier one.
  const [answered, setAnswered] = useState(false);
  const latest = useRef(0);

  useEffect(() => {
    const search = query.trim();
    const request = ++latest.current;
    setResults([]);
    setFailed(false);
    setAnswered(false);
    if (!search) return;
    const timer = setTimeout(() => {
      workItemService
        .getPage({ statuses: [], search, skip: 0, take: SEARCH_TAKE })
        .then((page) => {
          if (latest.current !== request) return;
          setResults(page.items);
          setAnswered(true);
        })
        .catch(() => {
          if (latest.current === request) setFailed(true);
        });
    }, SEARCH_DEBOUNCE_MS);
    return () => clearTimeout(timer);
  }, [query]);

  const offered = results.filter((w) => !exclude.has(w.id));

  return (
    <div className="chat-picker">
      <input
        type="search"
        className="chat-input"
        placeholder="Search work items by id or title…"
        aria-label={label}
        value={query}
        disabled={disabled}
        onChange={(e) => setQuery(e.target.value)}
      />
      {failed && <span className="chat-error">Could not search work items.</span>}
      {answered && results.length === 0 && (
        <span className="chat-muted">No matching work items.</span>
      )}
      {answered && results.length > 0 && offered.length === 0 && (
        <span className="chat-muted">Every match is already on the list.</span>
      )}
      {offered.length > 0 && (
        <ul className="chat-picker-results" aria-label="Matching work items">
          {offered.map((w) => (
            <li key={w.id}>
              <button
                type="button"
                className="chat-picker-result"
                disabled={disabled}
                onClick={() => {
                  onPick(w);
                  setQuery("");
                }}
              >
                <span className="chat-picker-id">{w.id}</span>
                <span className="chat-picker-title">{w.title}</span>
                <span className="chat-picker-status">{w.status}</span>
              </button>
            </li>
          ))}
        </ul>
      )}
    </div>
  );
}

/**
 * The chat's settings: tool groups, control level, whether it may create work items and, at level 2,
 * the controlled list. Shown on the start form and, with the changes applied one by one, in the open chat.
 */
export default function ChatSettings({
  tools,
  level,
  allowCreate,
  items,
  disabled = false,
  midChat,
  error,
  onToggleTool,
  onLevel,
  onAllowCreate,
  onAdd,
  onRemove,
  followed = [],
  onFollow,
  onStopFollowing,
}: {
  tools: ReadonlySet<string>;
  level: ChatControlLevel;
  /** Whether the chat may create work items, at any level. */
  allowCreate: boolean;
  items: ChatControlledItem[];
  disabled?: boolean;
  /** An open chat: a level or list change holds at once, a tool change from the next message. */
  midChat: boolean;
  error?: string | null;
  onToggleTool: (key: string) => void;
  onLevel: (level: ChatControlLevel) => void;
  onAllowCreate: (allow: boolean) => void;
  onAdd: (item: WorkItem) => void;
  onRemove: (workItemId: string) => void;
  /** The work items this chat follows (an open chat only). */
  followed?: ChatControlledItem[];
  onFollow?: (item: WorkItem) => void;
  onStopFollowing?: (workItemId: string) => void;
}) {
  const listed = new Set(items.map((i) => i.workItemId));
  return (
    <div className="chat-settings-body">
      <span className="chat-field-label">Tools</span>
      <div className="chat-tools">
        {TOOL_OPTIONS.map((t) => (
          <label key={t.key} className="chat-tool">
            <input
              type="checkbox"
              checked={tools.has(t.key)}
              disabled={disabled || (t.key === "repositories" && !tools.has("ild"))}
              onChange={() => onToggleTool(t.key)}
            />
            {t.label}
          </label>
        ))}
      </div>
      {midChat && (
        <span className="chat-muted">Tool changes apply from the following message.</span>
      )}

      <span className="chat-field-label">Control level</span>
      <div className="chat-levels" role="radiogroup" aria-label="Control level">
        {LEVELS.map((l) => (
          <label key={l.level} className="chat-level">
            <input
              type="radio"
              name="chat-control-level"
              checked={level === l.level}
              disabled={disabled}
              onChange={() => onLevel(l.level)}
            />
            <span>
              {l.label}
              <span className="chat-muted chat-level-hint"> {l.hint}</span>
            </span>
          </label>
        ))}
      </div>
      <label className="chat-level">
        <input
          type="checkbox"
          checked={allowCreate}
          disabled={disabled}
          onChange={(e) => onAllowCreate(e.target.checked)}
        />
        <span>
          Allow creating work items
          <span className="chat-muted chat-level-hint">
            {" "}
            At any level. Off, the chat can still propose edits and control what its level allows.
          </span>
        </span>
      </label>
      {midChat && (
        <span className="chat-muted">Level, list and creation changes apply at once.</span>
      )}

      {level === "OwnAndSelected" && (
        <>
          <span className="chat-field-label">Controlled work items</span>
          <div className="dependency-list chat-controlled-list">
            {items.length === 0 && <span className="chat-muted">None: this chat's own only.</span>}
            {items.map((item) => (
              <span
                key={item.workItemId}
                className={`dependency-tag chat-controlled-item${item.gone ? " chat-controlled-gone" : ""}`}
              >
                <span className="chat-controlled-id">{item.workItemId}</span>
                {item.gone ? (
                  <span className="chat-controlled-title">gone</span>
                ) : (
                  <>
                    {item.title && <span className="chat-controlled-title">{item.title}</span>}
                    {item.status && <span className="chat-controlled-status">{item.status}</span>}
                  </>
                )}
                <button
                  type="button"
                  className="dependency-remove-btn"
                  disabled={disabled}
                  onClick={() => onRemove(item.workItemId)}
                  aria-label={`Remove ${item.workItemId} from the list`}
                >
                  ×
                </button>
              </span>
            ))}
          </div>
          <WorkItemPicker exclude={listed} onPick={onAdd} disabled={disabled} />
        </>
      )}
      {midChat && level !== "CreateAndPropose" && onFollow && onStopFollowing && (
        <>
          <span className="chat-field-label">Following</span>
          <span className="chat-muted">
            The chat is woken when a followed work item's run parks, completes or fails, or its
            status changes to anything but Running or Human Feedback. A stop at the AI step limit is
            the operator's to continue.
          </span>
          <div className="dependency-list chat-followed-list">
            {followed.length === 0 && <span className="chat-muted">Nothing followed.</span>}
            {followed.map((item) => (
              <span key={item.workItemId} className={`dependency-tag chat-controlled-item`}>
                <span className="chat-controlled-id">{item.workItemId}</span>
                {item.gone ? (
                  <span className="chat-controlled-title">gone</span>
                ) : (
                  <>
                    {item.title && <span className="chat-controlled-title">{item.title}</span>}
                    {item.status && <span className="chat-controlled-status">{item.status}</span>}
                  </>
                )}
                <button
                  type="button"
                  className="dependency-remove-btn"
                  disabled={disabled}
                  onClick={() => onStopFollowing(item.workItemId)}
                  aria-label={`Stop following ${item.workItemId}`}
                >
                  ×
                </button>
              </span>
            ))}
          </div>
          <WorkItemPicker
            exclude={new Set(followed.map((i) => i.workItemId))}
            onPick={onFollow}
            disabled={disabled}
            label="Search work items to follow"
          />
        </>
      )}
      {error && (
        <span className="chat-error" role="alert">
          {error}
        </span>
      )}
    </div>
  );
}
