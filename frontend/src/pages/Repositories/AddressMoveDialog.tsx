import { useEffect } from "react";
import "./addresses.css";

interface Props {
  oldAddress: string;
  onAnswer: (sameRepository: boolean) => void;
  /** Back to the form, with nothing saved. */
  onCancel: () => void;
}

const TITLE = "Is this the same repository at a new address?";

export default function AddressMoveDialog({ oldAddress, onAnswer, onCancel }: Props) {
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") onCancel();
    };
    document.addEventListener("keydown", onKey);
    return () => document.removeEventListener("keydown", onKey);
  }, [onCancel]);

  return (
    <div className="modal-overlay" onMouseDown={onCancel}>
      <div
        className="modal-content"
        role="dialog"
        aria-modal="true"
        aria-label={TITLE}
        onMouseDown={(e) => e.stopPropagation()}
      >
        <div className="modal-header">
          <h2>{TITLE}</h2>
        </div>
        <div className="modal-body address-dialog">
          <p>
            Work items name this repository by its old address, <code>{oldAddress}</code>.
          </p>
          <p>
            If it is the same repository, the old address is kept and they run here as before. If it
            is another one, they no longer start here.
          </p>
        </div>
        <div className="modal-footer address-dialog-footer">
          <button type="button" className="btn btn-secondary" onClick={onCancel}>
            Cancel
          </button>
          <button type="button" className="btn btn-secondary" onClick={() => onAnswer(false)}>
            No, another one
          </button>
          <button type="button" className="btn btn-primary" onClick={() => onAnswer(true)}>
            Yes, the same
          </button>
        </div>
      </div>
    </div>
  );
}
