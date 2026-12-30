import type { CliReview, CliSettingChange } from "../../types";

interface Props {
  name: string;
  review: CliReview;
  /** Why the last Save was refused. */
  saveError?: string | null;
  saving?: boolean;
  onSave: () => void;
  onDiscard: () => void;
  /** Leaves the review held, to be offered again. */
  onClose: () => void;
}

function Value({ label, value }: { label: string; value: string }) {
  return (
    <div className="cli-review-value">
      <span>{label}</span>
      <code>{value}</code>
    </div>
  );
}

function SettingChange({ setting }: { setting: CliSettingChange }) {
  return (
    <li>
      <strong>{setting.path}</strong> {setting.change}
      {setting.old !== null && <Value label="Old" value={setting.old} />}
      {setting.new !== null && <Value label="New" value={setting.new} />}
    </li>
  );
}

export default function CliReviewDialog({
  name,
  review,
  saveError,
  saving = false,
  onSave,
  onDiscard,
  onClose,
}: Props) {
  const canSave = review.hasChanges && !review.error;
  return (
    <div className="modal-overlay" onMouseDown={onClose}>
      <div
        className="modal-content"
        role="dialog"
        aria-modal="true"
        aria-label={`Changes made in the CLI of ${name}`}
        onMouseDown={(e) => e.stopPropagation()}
      >
        <div className="modal-header">
          <h2>Changes made in the CLI of {name}</h2>
        </div>
        <div className="modal-body cli-review">
          {review.error && (
            <p role="alert" className="cli-review-error">
              {review.error}
            </p>
          )}
          {!review.error && !review.hasChanges && review.notKept.length === 0 && (
            <p>Nothing changed.</p>
          )}
          {review.changes.length > 0 && (
            <section>
              <h3>Settings</h3>
              <ul>
                {review.changes.map((setting) => (
                  <SettingChange key={setting.path} setting={setting} />
                ))}
              </ul>
            </section>
          )}
          {review.warnings.length > 0 && (
            <ul className="cli-review-warnings" aria-label="Warnings">
              {review.warnings.map((warning) => (
                <li key={warning}>{warning}</li>
              ))}
            </ul>
          )}
          {review.notKept.length > 0 && (
            <section>
              <h3>Not kept</h3>
              <p>These are not saved:</p>
              <ul>
                {review.notKept.map((entry) => (
                  <li key={entry.name}>
                    <strong>{entry.name}</strong>: {entry.reason}
                    {entry.value !== null && <code>{entry.value}</code>}
                  </li>
                ))}
              </ul>
            </section>
          )}
          {saveError && (
            <p role="alert" className="cli-review-error">
              {saveError}
            </p>
          )}
        </div>
        <div className="modal-footer">
          <button type="button" className="btn btn-secondary" onClick={onDiscard}>
            {canSave ? "Discard" : "Close"}
          </button>
          {canSave && (
            <button type="button" className="btn btn-primary" disabled={saving} onClick={onSave}>
              Save
            </button>
          )}
        </div>
      </div>
      <style>{`
        .cli-review {
          font-size: 0.8rem;
          line-height: 1.5;
          color: var(--text-2);
          overflow-wrap: anywhere;
        }
        .cli-review h3 {
          margin: 0.75rem 0 0.25rem;
          font-size: 0.8rem;
          color: var(--text);
        }
        .cli-review section:first-child h3 { margin-top: 0; }
        .cli-review p { margin: 0; }
        .cli-review ul { margin: 0; padding-left: 1.25rem; }
        .cli-review li + li { margin-top: 0.5rem; }
        .cli-review-value { display: flex; gap: 0.5rem; align-items: baseline; margin-top: 0.25rem; }
        .cli-review-value span { flex: none; width: 2rem; color: var(--text-2); }
        .cli-review-value code { flex: 1; min-width: 0; }
        .cli-review code {
          display: block;
          padding: 0.125rem 0.375rem;
          border-radius: 0.25rem;
          background-color: var(--surface-sunken);
          white-space: pre-wrap;
        }
        .cli-review ul.cli-review-warnings { margin-top: 0.75rem; color: var(--attention-text); }
        .cli-review .cli-review-error { margin-top: 0.5rem; color: var(--danger-text); }
      `}</style>
    </div>
  );
}
