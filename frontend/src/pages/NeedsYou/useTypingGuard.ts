import { useEffect } from "react";

const TEXT_FIELD =
  'textarea, select, [contenteditable]:not([contenteditable="false"]), input:not([type="checkbox"], [type="radio"], [type="button"], [type="submit"])';

/**
 * Keeps the keys a person is still typing from acting as shortcuts when the page removes the field they
 * were typing in: until they focus or click something else, or press Escape, such a key is prevented,
 * which the page's shortcuts take as not theirs. A field removed while read-only is not guarded: its text
 * was sent, so no later key is meant for it. A refused answer makes its field writable again.
 */
export function useTypingGuard(): void {
  useEffect(() => {
    let field: Element | null = null;
    const isField = (target: EventTarget | null): target is Element =>
      target instanceof Element && target.matches(TEXT_FIELD);
    const onMove = (e: Event) => {
      field = isField(e.target) ? e.target : null;
    };
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") field = null;
      else if (
        field &&
        !field.isConnected &&
        !field.matches("[readonly]") &&
        document.activeElement === document.body
      ) {
        if (e.key.length === 1 && !e.ctrlKey && !e.metaKey && !e.altKey) e.preventDefault();
      } else if (isField(e.target)) field = e.target;
    };
    window.addEventListener("focusin", onMove, true);
    window.addEventListener("pointerdown", onMove, true);
    window.addEventListener("keydown", onKey, true);
    return () => {
      window.removeEventListener("focusin", onMove, true);
      window.removeEventListener("pointerdown", onMove, true);
      window.removeEventListener("keydown", onKey, true);
    };
  }, []);
}
