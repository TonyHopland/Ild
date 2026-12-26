import { useEffect, useState, type ReactNode } from "react";
import { Link } from "react-router";
import type { MissingDetails } from "../../types";
import { errorMessage } from "../../utils/errorMessage";
import "./addresses.css";

interface Props {
  preview: MissingDetails;
  /** Writes the details and answers how many work items got any. */
  onFill: () => Promise<number>;
  onClose: () => void;
}

const TITLE = "Fill in missing details";

const workItems = (count: number) => (count === 1 ? "1 work item" : `${count} work items`);

export default function MissingDetailsDialog({ preview, onFill, onClose }: Props) {
  const [filling, setFilling] = useState(false);
  // How many were written of how many the preview offered then; it is read again after a write.
  const [result, setResult] = useState<{ written: number; of: number } | null>(null);
  const [error, setError] = useState<string | null>(null);
  const { total, repositories, loops, agents, duplicates, unmapped, withoutLoop } = preview;
  const offered = result === null && total > 0;

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape" && !filling) onClose();
    };
    document.addEventListener("keydown", onKey);
    return () => document.removeEventListener("keydown", onKey);
  }, [filling, onClose]);

  const fill = async () => {
    setFilling(true);
    setError(null);
    try {
      setResult({ written: await onFill(), of: total });
    } catch (err) {
      setError(errorMessage(err, "The details could not be filled in."));
    } finally {
      setFilling(false);
    }
  };

  return (
    <div className="modal-overlay" onMouseDown={() => !filling && onClose()}>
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
          {offered && (
            <>
              <p className="address-dialog-warning">
                Do this only on the ILD whose work items these are, never on a second ILD that joins
                the board: it could give them the wrong repositories, loops or AI agents.
              </p>
              {repositories.length > 0 && (
                <section>
                  <h3>Repository addresses</h3>
                  <ul>
                    {repositories.map((repository) => (
                      <li key={repository.id}>
                        <strong>{repository.name}</strong>: {workItems(repository.items)} get{" "}
                        <code>{repository.address}</code>
                      </li>
                    ))}
                  </ul>
                </section>
              )}
              <NamesToFill title="Loops" names={loops} />
              <NamesToFill title="AI agents" names={agents} />
            </>
          )}
          {result && (
            <p role="status">
              {result.written < result.of
                ? `${result.written} of ${workItems(result.of)} filled in. The rest were changed meanwhile, or the WorkItem Server is older than this ILD and must be updated too.`
                : `${workItems(result.written)} filled in.`}
            </p>
          )}
          {duplicates.length > 0 && (
            <section>
              <h3>Several repositories with one address</h3>
              <p>Work items with such an address do not start until only one of them is left.</p>
              <ul>
                {duplicates.map((duplicate) => (
                  <li key={duplicate.address}>
                    <code>{duplicate.address}</code>:{" "}
                    {duplicate.repositories.map((r) => r.name).join(", ")}
                  </li>
                ))}
              </ul>
            </section>
          )}
          <ItemsToSortOut title="No repository found" items={unmapped}>
            The repository they name is not on this ILD or has no address. Edit each one and choose
            its repository.
          </ItemsToSortOut>
          <ItemsToSortOut title="No loop found" items={withoutLoop}>
            Their tags name no loop on this ILD, or more than one. Edit each one and pick its loop.
          </ItemsToSortOut>
        </div>
        <div className="modal-footer modal-footer--sticky">
          {error && (
            <p role="alert" className="form-hint is-problem">
              {error}
            </p>
          )}
          <button type="button" className="btn btn-secondary" disabled={filling} onClick={onClose}>
            {offered ? "Cancel" : "Close"}
          </button>
          {offered && (
            <button
              type="button"
              className="btn btn-primary"
              disabled={filling}
              onClick={() => void fill()}
            >
              Fill in {workItems(total)}
            </button>
          )}
        </div>
      </div>
    </div>
  );
}

function NamesToFill({
  title,
  names,
}: {
  title: string;
  names: MissingDetails["loops" | "agents"];
}) {
  if (names.length === 0) return null;
  return (
    <section>
      <h3>{title}</h3>
      <ul>
        {names.map(({ name, items }) => (
          <li key={name}>
            <strong>{name}</strong>: {workItems(items)}
          </li>
        ))}
      </ul>
    </section>
  );
}

function ItemsToSortOut({
  title,
  items: { total, items },
  children,
}: {
  title: string;
  items: MissingDetails["unmapped" | "withoutLoop"];
  children: ReactNode;
}) {
  if (total === 0) return null;
  return (
    <section>
      <h3>
        {title} ({total})
      </h3>
      <p>{children}</p>
      <ul>
        {items.map((item) => (
          <li key={item.id}>
            <Link to={`/taskboard/${item.id}`}>#{item.id}</Link> {item.title}
          </li>
        ))}
      </ul>
      {total > items.length && <p>And {total - items.length} more.</p>}
    </section>
  );
}
