import { useEffect, useRef, useState } from "react";
import { workItemService } from "../../services/auth";
import type { ChatControlledItem, WorkItem } from "../../types";

const SEARCH_DEBOUNCE_MS = 250;
const SEARCH_TAKE = 20;

export function ItemTag({
  item,
  disabled,
  onRemove,
  removeLabel,
}: {
  item: ChatControlledItem;
  disabled: boolean;
  onRemove: (workItemId: string) => void;
  removeLabel: string;
}) {
  return (
    <span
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
        aria-label={removeLabel}
      >
        ×
      </button>
    </span>
  );
}

/**
 * Finds work items by id or title one page at a time, so an instance with many of them is never
 * loaded whole. Picking one hands it to `onPick`; the ones in `exclude` are not offered.
 */
export function WorkItemPicker({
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

/** The controlled list with the picked work item on it, once. */
export const addedItem = (items: ChatControlledItem[], item: WorkItem): ChatControlledItem[] =>
  items.some((i) => i.workItemId === item.id)
    ? items
    : [...items, { workItemId: item.id, title: item.title, status: item.status, gone: false }];
