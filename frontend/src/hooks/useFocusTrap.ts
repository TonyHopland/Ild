import { useLayoutEffect, type RefObject } from "react";

const FOCUSABLE =
  'button:not([disabled]), a[href], input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])';

interface FocusTrapOptions {
  /**
   * Where focus goes when the trap opens: the first control (default), the container itself
   * (which then needs `tabIndex={-1}`), or nowhere, for a dialog that places focus itself after
   * this hook is called.
   */
  initialFocus?: "first" | "container" | "none";
  /** Where focus goes when it closes. Defaults to whatever had focus when it opened. */
  returnTo?: RefObject<HTMLElement | null>;
}

/**
 * Makes `container` behave like a modal while `active`: Tab and Shift+Tab cycle inside it, and
 * when it closes focus returns to where it was (or to `returnTo`). It runs in a layout effect so
 * the opener is read before anything inside the dialog takes focus, and so focus is given back
 * before the dialog's own passive cleanups.
 */
export function useFocusTrap(
  active: boolean,
  container: RefObject<HTMLElement | null>,
  { initialFocus = "first", returnTo }: FocusTrapOptions = {},
) {
  useLayoutEffect(() => {
    const root = container.current;
    if (!active || !root) return;
    const opener = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    const openerId = opener?.id;
    const items = () => [...root.querySelectorAll<HTMLElement>(FOCUSABLE)];
    if (initialFocus === "first") items()[0]?.focus();
    else if (initialFocus === "container") root.focus();

    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key !== "Tab" || event.defaultPrevented) return;
      const at = document.activeElement;
      // A stacked dialog on top owns the Tab while focus is inside it.
      if (at && at !== document.body && !root.contains(at)) return;
      event.preventDefault();
      const all = items();
      if (all.length === 0) return;
      // Moved by hand, so the order is the one of `items` whatever the browser would pick.
      const index = all.indexOf(at as HTMLElement);
      const next = event.shiftKey
        ? (index <= 0 ? all.length : index) - 1
        : index < 0 || index === all.length - 1
          ? 0
          : index + 1;
      all[next].focus();
    };
    document.addEventListener("keydown", onKeyDown);

    return () => {
      document.removeEventListener("keydown", onKeyDown);
      const back = returnTo?.current ?? opener;
      back?.focus({ preventScroll: true });
      // The commit that closes a dialog can replace its opener (a list reloaded behind it, keyed
      // by version), so once it is done a replaced opener is found again by its id.
      queueMicrotask(() => {
        if (document.activeElement && document.activeElement !== document.body) return;
        const target = back?.isConnected || !openerId ? back : document.getElementById(openerId);
        target?.focus({ preventScroll: true });
      });
    };
  }, [active, container, initialFocus, returnTo]);
}
