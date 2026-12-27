import { useEffect, useRef } from "react";
import GlobalVariables from "../../GlobalVariables";
import { useFocusTrap } from "../../../hooks/useFocusTrap";

/**
 * The global variables, edited without leaving the loop that is open. It is the
 * same list as the Settings section; the loop's prompts read these names.
 */
export default function GlobalVariablesPanel({ onClose }: { onClose: () => void }) {
  const panelRef = useRef<HTMLDivElement>(null);
  useFocusTrap(true, panelRef);

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      // A variable's own dialog, when open, takes the Escape first.
      if (e.key === "Escape" && !panelRef.current?.querySelector(".modal-overlay")) onClose();
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [onClose]);

  return (
    <div className="modal-overlay" onMouseDown={onClose}>
      <div
        ref={panelRef}
        className="modal-content gv-panel"
        onMouseDown={(e) => e.stopPropagation()}
        role="dialog"
        aria-modal="true"
        aria-label="Global variables"
      >
        <GlobalVariables onClose={onClose} />
      </div>
      <style>{`
        /* As tall as its content, up to the window; longer lists scroll inside. */
        .gv-panel {
          max-width: 900px;
          width: 94%;
          max-height: 90vh;
          margin: 0;
          padding: 1rem;
        }
      `}</style>
    </div>
  );
}
