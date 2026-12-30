import { useCallback, useEffect, useRef, useState } from "react";
import { ApiError, GlobalVariable, type AiRequest } from "../../types";
import {
  GlobalVariableSettingKeys,
  globalVariableService,
  settingsService,
} from "../../services/auth";
import { useJoinThenRefresh } from "../../hooks/useJoinThenRefresh";
import { useSharedWorkItemHub } from "../../hooks/useWorkItemHub";
import type { TypedSignalRMessage } from "../../types/signalr";
import RequestCard from "../../components/RequestCard";
import { requestService } from "../../services/requests";
import VariableDialog from "./VariableDialog";
import VariableRow from "./VariableRow";

/** The setting's default, used while it is being read or when it cannot be. */
const DEFAULT_LIMIT = 4000;

const sameName = (a: string, b: string) => a.toUpperCase() === b.toUpperCase();

/** The variable a request is about, and whether it exists. */
const nameOf = (request: AiRequest) => String((request.payload as { name?: string }).name ?? "");
const existsAt = (request: AiRequest) =>
  (request.snapshot as { exists?: boolean } | null)?.exists === true;

/**
 * `onClose`, when given, adds a Close button beside New variable: the page is shown in a dialog,
 * which following a "Used by" link also closes.
 */
export default function GlobalVariables({ onClose }: { onClose?: () => void }) {
  const [variables, setVariables] = useState<GlobalVariable[]>([]);
  const [isLoading, setIsLoading] = useState(true);
  const [loadError, setLoadError] = useState<string | null>(null);
  const [limit, setLimit] = useState(DEFAULT_LIMIT);
  const [dialog, setDialog] = useState<{ variable: GlobalVariable | null } | null>(null);
  const [proposals, setProposals] = useState<AiRequest[]>([]);
  const [proposalsError, setProposalsError] = useState<string | null>(null);
  // Why the last decision made here was refused: its card leaves the list on the
  // re-read, so the reason is shown on the page instead.
  const [refusal, setRefusal] = useState<{ name: string; reason: string } | null>(null);
  // Only the latest read fills the lists: a reload after a save must not be
  // overwritten by an earlier read that answers after it.
  const loadSeq = useRef(0);

  const load = useCallback(async () => {
    const seq = ++loadSeq.current;
    const [list, pending] = await Promise.allSettled([
      globalVariableService.getAll(),
      requestService.list({ kind: "globalVariable", state: "pending" }),
    ]);
    if (seq !== loadSeq.current) return;
    if (list.status === "fulfilled") {
      setVariables(list.value);
      setLoadError(null);
    } else {
      setLoadError((list.reason as ApiError | Error).message);
    }
    if (pending.status === "fulfilled") {
      setProposals(pending.value);
      setProposalsError(null);
    } else {
      setProposalsError((pending.reason as ApiError | Error).message);
    }
    setIsLoading(false);
  }, []);

  useEffect(() => {
    void load();
  }, [load]);

  // A suggestion made or decided anywhere, or a variable written that made some
  // stale, is a hint to read both lists again. Read once more after every
  // (re)connect, since a hint sent while away is lost.
  const hub = useSharedWorkItemHub();
  const { on, off } = hub;
  useJoinThenRefresh(hub, null, load);

  useEffect(() => {
    const onChanged = (
      message: TypedSignalRMessage<"RequestCreated"> | TypedSignalRMessage<"RequestDecided">,
    ) => {
      if (message.payload.kind === "globalVariable") void load();
    };
    on("RequestCreated", onChanged);
    on("RequestDecided", onChanged);
    return () => {
      off("RequestCreated", onChanged);
      off("RequestDecided", onChanged);
    };
  }, [on, off, load]);

  useEffect(() => {
    let active = true;
    settingsService
      .get(GlobalVariableSettingKeys.MaxLength)
      .then((s) => {
        const n = parseInt(s.value, 10);
        if (active && !Number.isNaN(n)) setLimit(n);
      })
      // The server enforces the limit either way; the counter falls back to the default.
      .catch(() => {});
    return () => {
      active = false;
    };
  }, []);

  const listed = (p: AiRequest) => variables.some((v) => sameName(nameOf(p), v.name));
  // Grouped by what the server said of each, never by the variables list alone,
  // which may not have loaded.
  const newVariableProposals = proposals.filter((p) => !existsAt(p) && !listed(p));
  const unlistedProposals = proposals.filter((p) => existsAt(p) && !listed(p));
  const suggestionCards = (list: AiRequest[]) =>
    list.length > 0 && (
      <div className="gv-suggestions">
        {list.map((p) => (
          <RequestCard
            key={p.id}
            request={p}
            onSettled={(reason) => {
              setRefusal(reason === null ? null : { name: nameOf(p), reason });
              void load();
            }}
          />
        ))}
      </div>
    );

  if (isLoading) {
    return <p>Loading...</p>;
  }

  return (
    <>
      <div className="gv-header">
        <div className="settings-pane-header">
          <h2>Global variables</h2>
        </div>
        <div className="gv-header-actions">
          <button className="btn btn-primary" onClick={() => setDialog({ variable: null })}>
            New variable
          </button>
          {onClose && (
            <button type="button" className="btn btn-secondary" onClick={onClose}>
              Close
            </button>
          )}
        </div>
      </div>
      <p className="gv-intro">
        Values every loop prompt can read with <code>{"{{Global.<name>}}"}</code>. A run stops
        before a node that uses a missing or empty one. Edits have no history. Agents can only
        suggest changes, which you approve here.
      </p>

      {loadError && (
        <div className="gv-error" role="alert">
          {`Couldn't load the global variables: ${loadError}`}{" "}
          <button className="btn btn-secondary btn-small" onClick={() => void load()}>
            Retry
          </button>
        </div>
      )}
      {refusal && (
        <div className="gv-error" role="alert">
          {`The suggestion for ${refusal.name} was not applied: ${refusal.reason}`}{" "}
          <button className="btn btn-secondary btn-small" onClick={() => setRefusal(null)}>
            Dismiss
          </button>
        </div>
      )}
      {proposalsError && (
        <div className="gv-error" role="alert">
          {`Couldn't load the suggestions: ${proposalsError}`}{" "}
          <button className="btn btn-secondary btn-small" onClick={() => void load()}>
            Retry
          </button>
        </div>
      )}

      {variables.length === 0 && !loadError ? (
        <p className="gv-empty">No global variables yet.</p>
      ) : (
        <div className="gv-list">
          {variables.map((v) => (
            <div key={v.id} className="gv-entry">
              <VariableRow
                variable={v}
                onEdit={() => setDialog({ variable: v })}
                reload={load}
                onFollowUsedBy={onClose}
              />
              {suggestionCards(proposals.filter((p) => sameName(nameOf(p), v.name)))}
            </div>
          ))}
        </div>
      )}

      {newVariableProposals.length > 0 && (
        <section className="gv-new" aria-label="New variables">
          <h2 className="gv-new-title">New variables</h2>
          {suggestionCards(newVariableProposals)}
        </section>
      )}

      {unlistedProposals.length > 0 && (
        <section className="gv-new" aria-label="Suggestions for variables not listed">
          <h2 className="gv-new-title">Suggestions for variables not listed above</h2>
          {suggestionCards(unlistedProposals)}
        </section>
      )}

      {dialog && (
        <VariableDialog
          variable={dialog.variable}
          limit={limit}
          onClose={() => setDialog(null)}
          reload={load}
        />
      )}

      <style>{`
        .gv-header {
          display: flex;
          justify-content: space-between;
          align-items: center;
        }

        .gv-header-actions {
          display: flex;
          gap: 0.5rem;
        }

        .gv-intro,
        .gv-empty {
          color: var(--text-2);
          font-size: 0.875rem;
        }

        .gv-error {
          color: var(--danger-text);
          font-size: 0.875rem;
          margin: 0.5rem 0;
        }

        .gv-list {
          display: flex;
          flex-direction: column;
          gap: 0.75rem;
        }

        .gv-suggestions {
          margin: 0.5rem 0 0 1.5rem;
        }

        .gv-new {
          margin-top: 1.5rem;
        }

        .gv-new-title {
          color: var(--text);
          font-size: 1rem;
        }

        .gv-row {
          display: flex;
          align-items: flex-start;
          gap: 0.75rem;
          background-color: var(--surface);
          border: 1px solid var(--border);
          border-radius: 0.5rem;
          padding: 0.75rem 1rem;
        }

        .gv-row-main {
          flex: 1;
          min-width: 0;
        }

        .gv-row-head {
          display: flex;
          flex-wrap: wrap;
          align-items: center;
          gap: 0.75rem;
        }

        .gv-name {
          min-width: 0;
          overflow-wrap: anywhere;
          color: var(--text);
          font-weight: 600;
        }

        .gv-updated {
          color: var(--text-2);
          font-size: 0.75rem;
        }

        .gv-actions {
          display: flex;
          gap: 0.5rem;
        }

        .gv-value {
          white-space: pre-wrap;
          word-break: break-word;
          color: var(--text);
          font-size: 0.85rem;
          margin: 0.5rem 0;
        }

        .gv-used-by {
          color: var(--text-2);
          font-size: 0.8rem;
        }

        .gv-used-by a {
          color: var(--accent-text);
        }

        .gv-value-input {
          font-family: inherit;
          resize: vertical;
        }

        /* Phone: the buttons go below, so the name and value get the whole width. */
        @media (max-width: 767px) {
          .gv-row {
            flex-direction: column;
            align-items: stretch;
          }
        }
      `}</style>
    </>
  );
}
