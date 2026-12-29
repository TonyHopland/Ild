import { useEffect } from "react";

interface ConfirmModalProps {
  isOpen: boolean;
  title: string;
  message: string;
  /** What the action will affect, listed under the message. */
  items?: string[];
  /** What else to know, under the list. */
  notes?: string[];
  /** Set while what the confirmation says is still being fetched. */
  busy?: boolean;
  onConfirm: () => void;
  onCancel: () => void;
  /** Label for the confirm button. Defaults to "Delete". */
  confirmText?: string;
  /** Whether confirming destroys something, which colours its button. Defaults to true. */
  danger?: boolean;
  /** Put the keyboard on Cancel when the dialog opens. */
  focusCancel?: boolean;
}

export default function ConfirmModal({
  isOpen,
  title,
  message,
  onConfirm,
  onCancel,
  items = [],
  notes = [],
  busy = false,
  confirmText = "Delete",
  danger = true,
  focusCancel = false,
}: ConfirmModalProps) {
  useEffect(() => {
    if (!isOpen) return;
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") onCancel();
    };
    document.addEventListener("keydown", onKey);
    return () => document.removeEventListener("keydown", onKey);
  }, [isOpen, onCancel]);

  if (!isOpen) return null;

  return (
    <div className="modal-overlay" onMouseDown={onCancel}>
      <div
        className="modal-content confirm-modal-content"
        onMouseDown={(e) => e.stopPropagation()}
        role="dialog"
        aria-modal="true"
        aria-label={title}
      >
        <div className="modal-header">
          <h2>{title}</h2>
        </div>
        <div className="modal-body" aria-busy={busy}>
          <p>{message}</p>
          {items.length > 0 && (
            <ul>
              {items.map((item, index) => (
                <li key={index}>{item}</li>
              ))}
            </ul>
          )}
          {notes.map((note) => (
            <p key={note}>{note}</p>
          ))}
        </div>
        <div className="modal-footer">
          <button
            type="button"
            className="btn btn-secondary"
            autoFocus={focusCancel}
            onClick={onCancel}
          >
            Cancel
          </button>
          <button
            type="button"
            className={`btn ${danger ? "btn-danger" : "btn-primary"}`}
            disabled={busy}
            onClick={onConfirm}
          >
            {confirmText}
          </button>
        </div>
      </div>
    </div>
  );
}
