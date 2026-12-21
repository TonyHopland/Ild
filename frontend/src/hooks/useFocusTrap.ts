import { useEffect, type RefObject } from "react";

const FOCUSABLE =
  'button:not([disabled]), a[href], input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])';

/**
 * Makes `container` behave like a modal while `active`: focus moves into it, Tab and Shift+Tab
 * cycle inside it, and when it closes focus returns to `returnTo`.
 */
export function useFocusTrap(
  active: boolean,
  container: RefObject<HTMLElement | null>,
  returnTo: RefObject<HTMLElement | null>,
) {
  useEffect(() => {
    const root = container.current;
    if (!active || !root) return;
    const items = () => [...root.querySelectorAll<HTMLElement>(FOCUSABLE)];
    items()[0]?.focus();
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key !== "Tab") return;
      const all = items();
      if (all.length === 0) {
        event.preventDefault();
        return;
      }
      // Always moved by hand, so the order is the one of `items` whatever the browser would pick.
      event.preventDefault();
      const at = all.indexOf(document.activeElement as HTMLElement);
      const next = event.shiftKey
        ? (at <= 0 ? all.length : at) - 1
        : at < 0 || at === all.length - 1
          ? 0
          : at + 1;
      all[next].focus();
    };
    document.addEventListener("keydown", onKeyDown);
    return () => {
      document.removeEventListener("keydown", onKeyDown);
      returnTo.current?.focus({ preventScroll: true });
    };
  }, [active, container, returnTo]);
}
