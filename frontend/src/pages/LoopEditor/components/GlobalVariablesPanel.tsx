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
        <div className="gv-panel-close">
          <button type="button" className="btn btn-secondary btn-sm" onClick={onClose}>
            Close
          </button>
        </div>
        <div className="gv-panel-body">
          <GlobalVariables />
        </div>
      </div>
      <style>{`
        .gv-panel {
          max-width: 900px;
          width: 94%;
          height: 90vh;
          margin: 0;
          padding: 1rem;
        }

        .gv-panel-close {
          display: flex;
          justify-content: flex-end;
          margin-bottom: 0.5rem;
        }
      `}</style>
    </div>
  );
}
