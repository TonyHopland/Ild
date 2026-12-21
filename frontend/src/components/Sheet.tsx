import { useEffect, useLayoutEffect, useRef, type ReactNode } from "react";
import { createPortal } from "react-dom";
import { useFocusTrap } from "../hooks/useFocusTrap";
import "./Sheet.css";

/**
 * A panel that slides up from the bottom of a phone screen over a dimmed page:
 * the app menu, the board's filters. It is modal: the page behind it is inert
 * while it is open and Tab stays inside it. Tapping the page behind it or
 * pressing Escape closes it, and focus goes back to whatever opened it.
 */
export default function Sheet({
  title,
  onClose,
  children,
}: {
  title: string;
  onClose: () => void;
  children: ReactNode;
}) {
  const panelRef = useRef<HTMLDivElement>(null);

  // Declared before the trap, so the page is live again by the time focus goes back to the opener.
  useLayoutEffect(() => {
    // Drawn outside the app's root, so the whole app behind it can be made inert.
    const page = document.getElementById("root");
    const wasInert = page?.hasAttribute("inert") ?? false;
    page?.setAttribute("inert", "");
    return () => {
      if (!wasInert) page?.removeAttribute("inert");
    };
  }, []);
  useFocusTrap(true, panelRef, { initialFocus: "container" });

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") onClose();
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [onClose]);

  return createPortal(
    <>
      <div className="sheet-scrim" onClick={onClose} />
      <div
        ref={panelRef}
        className="sheet"
        role="dialog"
        aria-modal="true"
        aria-label={title}
        tabIndex={-1}
      >
        <div className="sheet-grab" aria-hidden="true" />
        <h2 className="sheet-title">{title}</h2>
        {children}
      </div>
    </>,
    document.body,
  );
}
