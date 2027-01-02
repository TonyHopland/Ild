import { useLayoutEffect, type RefObject } from "react";
import { isShortcutEvent } from "../utils/keyboard";
import { useLatest } from "./useLatest";

/** While enabled, the keys 1 to 9 press the answers of `controls`, counted from 0. */
export function useNumberShortcuts(
  enabled: boolean,
  controls: RefObject<Element | null>,
  press: (index: number) => void,
): void {
  const pressRef = useLatest(press);
  // A layout effect, so a key pressed right after the answers are drawn presses one.
  useLayoutEffect(() => {
    if (!enabled) return;
    const onKey = (e: KeyboardEvent) => {
      if (!isShortcutEvent(e, controls.current) || !/^[1-9]$/.test(e.key)) return;
      e.preventDefault();
      pressRef.current(Number(e.key) - 1);
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [enabled, controls, pressRef]);
}
