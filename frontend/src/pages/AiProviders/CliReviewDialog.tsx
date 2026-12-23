import type { CliReview, CliServerChange } from "../../types";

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

function ServerChange({ server }: { server: CliServerChange }) {
  return (
    <li>
      <strong>{server.name}</strong> {server.change}
      {(server.command || server.url) && (
        <code>{server.url ?? [server.command, ...server.args].join(" ")}</code>
      )}
      {server.env.length > 0 && <div>Environment (values hidden): {server.env.join(", ")}</div>}
      {server.headers.length > 0 && <div>Headers (values hidden): {server.headers.join(", ")}</div>}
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
          {!review.error && !review.hasChanges && <p>Nothing changed.</p>}
          {review.model && (
            <section>
              <h3>Model</h3>
              <p>
                {review.model.from || "(none)"} → <strong>{review.model.to || "(none)"}</strong>
              </p>
            </section>
          )}
          {review.servers.length > 0 && (
            <section>
              <h3>MCP servers</h3>
              <ul>
                {review.servers.map((server) => (
                  <ServerChange key={server.name} server={server} />
                ))}
              </ul>
            </section>
          )}
          {review.config.length > 0 && (
            <section>
              <h3>OpenCode config</h3>
              <ul>
                {review.config.map(({ path, value }) => (
                  <li key={path}>
                    {path} {value === null ? "removed" : <code>{value}</code>}
                  </li>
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
              <p>ILD has no setting for these, so they are dropped:</p>
              <ul>
                {review.notKept.map((entry) => (
                  <li key={entry}>{entry}</li>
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
          color: #c0c0d0;
          overflow-wrap: anywhere;
        }
        .cli-review h3 {
          margin: 0.75rem 0 0.25rem;
          font-size: 0.8rem;
          color: #e0e0e0;
        }
        .cli-review section:first-child h3 { margin-top: 0; }
        .cli-review p { margin: 0; }
        .cli-review ul { margin: 0; padding-left: 1.25rem; }
        .cli-review code {
          display: block;
          padding: 0.125rem 0.375rem;
          border-radius: 0.25rem;
          background-color: #15151e;
          white-space: pre-wrap;
        }
        .cli-review ul.cli-review-warnings { margin-top: 0.75rem; color: #f59e0b; }
        .cli-review .cli-review-error { margin-top: 0.5rem; color: #ef4444; }
      `}</style>
    </div>
  );
}
