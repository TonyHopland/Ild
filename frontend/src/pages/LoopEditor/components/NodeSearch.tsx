import { useEffect, useMemo, useRef, useState } from "react";
import type { Node } from "@xyflow/react";
import { findNodes } from "../../../utils/nodeSearch";

interface NodeSearchProps {
  nodes: Node[];
  onClose: () => void;
  /** The hit to show: pans to it, opening the group it is in. */
  onShowNode: (nodeId: string) => void;
}

/** The find box of the canvas: matches node labels and prompt text, Enter steps through the hits. */
export function NodeSearch({ nodes, onClose, onShowNode }: NodeSearchProps) {
  const [query, setQuery] = useState("");
  const [current, setCurrent] = useState(0);
  const inputRef = useRef<HTMLInputElement>(null);
  const hits = useMemo(() => findNodes(nodes, query), [nodes, query]);
  // The hits only change with the nodes' text, so showing one is not repeated by a drag.
  const hitKey = hits.join("|");

  useEffect(() => {
    inputRef.current?.focus();
    inputRef.current?.select();
  }, []);

  useEffect(() => {
    setCurrent(0);
    if (hits.length > 0) onShowNode(hits[0]);
    // eslint-disable-next-line react-hooks/exhaustive-deps -- a new query, not a new callback, moves to the first hit
  }, [query, hitKey]);

  const step = (by: number) => {
    if (hits.length === 0) return;
    const next = (current + by + hits.length) % hits.length;
    setCurrent(next);
    onShowNode(hits[next]);
  };

  return (
    <div className="loop-search" role="search">
      <input
        ref={inputRef}
        className="loop-search-input"
        type="search"
        placeholder="Find a node"
        aria-label="Find a node"
        value={query}
        onChange={(event) => setQuery(event.target.value)}
        onKeyDown={(event) => {
          if (event.key === "Enter") {
            event.preventDefault();
            step(event.shiftKey ? -1 : 1);
          } else if (event.key === "Escape") {
            event.preventDefault();
            event.stopPropagation();
            onClose();
          }
        }}
      />
      <span className="loop-search-count" aria-live="polite">
        {query.trim() === ""
          ? ""
          : hits.length === 0
            ? "No match"
            : `${current + 1} of ${hits.length}`}
      </span>
      <button
        type="button"
        className="loop-search-step"
        aria-label="Previous match"
        onClick={() => step(-1)}
      >
        ↑
      </button>
      <button
        type="button"
        className="loop-search-step"
        aria-label="Next match"
        onClick={() => step(1)}
      >
        ↓
      </button>
      <button
        type="button"
        className="loop-search-step"
        aria-label="Close search"
        onClick={onClose}
      >
        ✕
      </button>
    </div>
  );
}
