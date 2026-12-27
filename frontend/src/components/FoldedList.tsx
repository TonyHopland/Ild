import { useState, type ReactNode } from "react";

/** How many entries show before "Show all". */
const FOLD_LIMIT = 5;

/** A list shown by its first entries, with a button for the rest. */
export default function FoldedList<T>({
  items,
  noun,
  buttonClassName = "",
  children,
}: {
  items: T[];
  noun?: string;
  buttonClassName?: string;
  children: (shownItems: T[]) => ReactNode;
}) {
  const [open, setOpen] = useState(false);
  return (
    <>
      {children(open ? items : items.slice(0, FOLD_LIMIT))}
      {items.length > FOLD_LIMIT && (
        <button
          type="button"
          className={`btn btn-sm btn-ghost ${buttonClassName}`.trim()}
          onClick={() => setOpen((v) => !v)}
        >
          {open ? "Show fewer" : ["Show all", items.length, noun].filter(Boolean).join(" ")}
        </button>
      )}
    </>
  );
}
