import { useEffect, useLayoutEffect, useRef, type ReactNode } from "react";
import { useFocusTrap } from "../../hooks/useFocusTrap";

/** A dialog holding a form, which cannot be closed while `busy`: what it sent is still to answer. */
export default function FormDialog({
  title,
  label = title,
  busy,
  submitLabel,
  submitDisabled = false,
  onSubmit,
  onClose,
  children,
}: {
  title: string;
  /** The accessible name, where it differs from the title. */
  label?: string;
  busy: boolean;
  submitLabel: string;
  submitDisabled?: boolean;
  onSubmit: () => void;
  onClose: () => void;
  children: ReactNode;
}) {
  const dialogRef = useRef<HTMLDivElement>(null);
  const bodyRef = useRef<HTMLDivElement>(null);
  useFocusTrap(true, dialogRef, { initialFocus: "none" });
  useLayoutEffect(() => {
    bodyRef.current?.querySelector<HTMLElement>("input, select, textarea")?.focus();
  }, []);

  const dismiss = () => {
    if (!busy) onClose();
  };

  // On the document: disabling the focused button while busy drops focus to the body.
  useEffect(() => {
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key !== "Escape" || event.defaultPrevented) return;
      const at = document.activeElement;
      // Escape elsewhere, such as in the chat, is not meant for this dialog.
      if (at && at !== document.body && !dialogRef.current?.contains(at)) return;
      event.preventDefault();
      dismiss();
    };
    document.addEventListener("keydown", onKeyDown);
    return () => document.removeEventListener("keydown", onKeyDown);
  });

  return (
    <div className="modal-overlay" onMouseDown={dismiss}>
      <div
        ref={dialogRef}
        className="modal-content"
        onMouseDown={(e) => e.stopPropagation()}
        role="dialog"
        aria-modal="true"
        aria-label={label}
      >
        <div className="modal-header">
          <h2>{title}</h2>
          <button
            type="button"
            className="btn-close"
            aria-label="Close"
            disabled={busy}
            onClick={dismiss}
          >
            &times;
          </button>
        </div>
        <div className="modal-body" ref={bodyRef}>
          {children}
        </div>
        <div className="modal-footer">
          <button type="button" className="btn btn-secondary" disabled={busy} onClick={dismiss}>
            Cancel
          </button>
          <button
            type="button"
            className="btn btn-primary"
            disabled={busy || submitDisabled}
            onClick={onSubmit}
          >
            {submitLabel}
          </button>
        </div>
      </div>
    </div>
  );
}
