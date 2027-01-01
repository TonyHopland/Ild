import { useEffect, useLayoutEffect, useRef, type MouseEvent, type RefObject } from "react";
import { useLatest } from "../../hooks/useLatest";
import { isShortcutEvent } from "../../utils/keyboard";

const HOLD_MS = 1000;

/**
 * Holds the answers for a moment after the page moved to another entry by itself, so a second key
 * press or click meant for the entry before does not answer it. Nothing is drawn differently.
 */
export function useMovedOnHold(
  movedOn: boolean,
  selectedId: string | null,
  controls: RefObject<Element | null>,
) {
  const hold = useRef<{ id: string | null; until: number } | null>(null);
  const selected = useLatest(selectedId);

  // A layout effect, so no key or click reaches the entry between its being drawn and the hold.
  useLayoutEffect(() => {
    if (movedOn) hold.current = { id: selectedId, until: Date.now() + HOLD_MS };
  }, [movedOn, selectedId]);

  // With no id, whatever is selected next is held: the list was empty when the page moved on.
  const isHeld = () =>
    hold.current !== null &&
    Date.now() < hold.current.until &&
    (hold.current.id === null || hold.current.id === selected.current);

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (isHeld() && /^[1-9]$/.test(e.key) && isShortcutEvent(e, controls.current))
        e.preventDefault();
    };
    window.addEventListener("keydown", onKey, true);
    return () => window.removeEventListener("keydown", onKey, true);
    // eslint-disable-next-line react-hooks/exhaustive-deps -- isHeld reads only refs
  }, []);

  return {
    release: () => {
      hold.current = null;
    },
    onClickCapture: (e: MouseEvent) => {
      if (!isHeld() || !(e.target instanceof Element) || !e.target.closest("button")) return;
      e.preventDefault();
      e.stopPropagation();
    },
  };
}
