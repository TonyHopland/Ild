import { useEffect, useId, useRef, useState, type KeyboardEvent } from "react";
import { workItemService } from "../../services/auth";
import type { ChatListedItem, WorkItem } from "../../types";

const SEARCH_DEBOUNCE_MS = 250;
const SEARCH_TAKE = 20;

export function ItemTag({
  item,
  disabled,
  onRemove,
  removeLabel,
}: {
  item: ChatListedItem;
  disabled: boolean;
  onRemove: (workItemId: string) => void;
  removeLabel: string;
}) {
  return (
    <span className={`dependency-tag chat-listed-item${item.gone ? " chat-listed-gone" : ""}`}>
      <span className="chat-listed-id">{item.workItemId}</span>
      {item.gone ? (
        <span className="chat-listed-title">gone</span>
      ) : (
        <>
          {item.title && (
            <span className="chat-listed-title" title={item.title}>
              {item.title}
            </span>
          )}
          {item.status && <span className="chat-listed-status">{item.status}</span>}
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
 * A combobox: the focus stays in the search box, ready for the next item after a pick.
 */
export function WorkItemPicker({
  exclude,
  onPick,
  disabled = false,
  label = "Search work items to add",
}: {
  exclude: ReadonlySet<string>;
  label?: string;
  onPick: (item: WorkItem) => void;
  disabled?: boolean;
}) {
  const [query, setQuery] = useState("");
  const [found, setFound] = useState<{ search: string; items: WorkItem[] } | null>(null);
  const [failed, setFailed] = useState(false);
  // The highlighted work item; null until a search's results have one to offer.
  const [highlighted, setHighlighted] = useState<string | null>(null);
  // Closed with Escape, until the person types or presses Down.
  const [dismissed, setDismissed] = useState(false);
  const latest = useRef(0);
  const input = useRef<HTMLInputElement>(null);
  const id = useId();
  const listId = `${id}-results`;
  const optionId = (index: number) => `${id}-option-${index}`;

  useEffect(() => {
    const search = query.trim();
    const request = ++latest.current;
    setFound(null);
    setFailed(false);
    if (!search) return;
    const timer = setTimeout(() => {
      workItemService
        .getPage({ statuses: [], search, skip: 0, take: SEARCH_TAKE })
        .then((page) => {
          if (latest.current !== request) return;
          setFound({ search, items: page.items });
          setHighlighted(null);
        })
        .catch(() => {
          if (latest.current === request) setFailed(true);
        });
    }, SEARCH_DEBOUNCE_MS);
    return () => clearTimeout(timer);
  }, [query]);

  // Results of an earlier search are neither shown nor picked while the typed one is under way.
  const results = found?.search === query.trim() ? found.items : null;
  const offered = results?.filter((w) => !exclude.has(w.id)) ?? [];
  const showing = !dismissed && offered.length > 0;
  // Followed by id, as the list shrinks under it when a save is read back. Gone itself, the next one takes over.
  const from = Math.max(0, results?.findIndex((w) => w.id === highlighted) ?? 0);
  const active =
    results?.slice(from).find((w) => !exclude.has(w.id)) ?? offered[offered.length - 1];
  const activeIndex = active ? offered.indexOf(active) : -1;
  const activeOptionId = showing ? optionId(activeIndex) : undefined;
  // Held by id from the first showing, so an item offered again above it does not take the highlight.
  if (active && active.id !== highlighted) setHighlighted(active.id);

  useEffect(() => {
    if (activeOptionId)
      document.getElementById(activeOptionId)?.scrollIntoView?.({ block: "nearest" });
  }, [activeOptionId]);

  const pick = (item: WorkItem) => {
    if (disabled) return;
    onPick(item);
    setQuery("");
    input.current?.focus();
  };

  const onKeyDown = (e: KeyboardEvent<HTMLInputElement>) => {
    // While an input method composes, the keys are its own. Safari's Enter that ends a
    // composition arrives with isComposing false and only keyCode 229 to tell it apart.
    if (e.nativeEvent.isComposing || e.nativeEvent.keyCode === 229) return;
    if (e.key === "Enter") {
      // Never submits a surrounding form, results or not.
      e.preventDefault();
      if (showing) pick(active!);
    } else if (e.key === "Escape" && showing) {
      // Closes the results only: not the chat or the settings around the box.
      e.preventDefault();
      e.stopPropagation();
      setDismissed(true);
    } else if (e.key === "ArrowDown" && dismissed && offered.length > 0) {
      e.preventDefault();
      setDismissed(false);
    } else if ((e.key === "ArrowDown" || e.key === "ArrowUp") && showing) {
      e.preventDefault();
      const step = e.key === "ArrowDown" ? 1 : -1;
      setHighlighted(offered[(activeIndex + step + offered.length) % offered.length].id);
    }
  };

  return (
    <div className="chat-picker">
      <input
        ref={input}
        type="search"
        role="combobox"
        aria-expanded={showing}
        aria-controls={showing ? listId : undefined}
        aria-activedescendant={activeOptionId}
        aria-autocomplete="list"
        autoComplete="off"
        className="chat-input"
        placeholder="Search work items by id or title…"
        aria-label={label}
        value={query}
        disabled={disabled}
        onChange={(e) => {
          setQuery(e.target.value);
          setDismissed(false);
        }}
        onKeyDown={onKeyDown}
      />
      {failed && <span className="chat-error">Could not search work items.</span>}
      {results?.length === 0 && <span className="chat-muted">No matching work items.</span>}
      {!!results?.length && offered.length === 0 && (
        <span className="chat-muted">Every match is already on the list.</span>
      )}
      {showing && (
        <ul
          id={listId}
          className="chat-picker-results"
          role="listbox"
          tabIndex={-1}
          aria-label="Matching work items"
        >
          {offered.map((w, index) => (
            <li
              key={w.id}
              id={optionId(index)}
              role="option"
              aria-selected={index === activeIndex}
              aria-disabled={disabled || undefined}
              className="chat-picker-result"
              // The press must not take the focus from the search box.
              onMouseDown={(e) => e.preventDefault()}
              onClick={() => pick(w)}
            >
              <span className="chat-picker-id">{w.id}</span>
              <span className="chat-picker-title" title={w.title}>
                {w.title}
              </span>
              <span className="chat-picker-status">{w.status}</span>
            </li>
          ))}
        </ul>
      )}
    </div>
  );
}

/** The selected list with the picked work item on it, once. */
export const addedItem = (items: ChatListedItem[], item: WorkItem): ChatListedItem[] =>
  items.some((i) => i.workItemId === item.id)
    ? items
    : [...items, { workItemId: item.id, title: item.title, status: item.status, gone: false }];
