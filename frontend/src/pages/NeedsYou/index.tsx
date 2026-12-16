import { useEffect, useState } from "react";
import { Link } from "react-router";
import RequestCard from "../../components/RequestCard";
import { useNeedsYou, type NeedsYouEntry } from "../../hooks/useNeedsYou";
import { repositoryService } from "../../services/auth";
import type { Repository } from "../../types";
import { ROUTES } from "../../utils/constants";
import { feedbackReasonLabel, workItemStatusLabel } from "../../utils/labels";
import { formatRelativeTime } from "../../utils/relativeTime";
import { requestKindLabel } from "../../utils/requests";
import { repositoryName } from "../../utils/repositoryName";
import "./NeedsYou.css";

const ALL = "";

/** A work item parked for a person that no request explains: the run waits on a question or a failure. */
function ParkedEntry({ entry }: { entry: Extract<NeedsYouEntry, { type: "parked" }> }) {
  const { item } = entry;
  const reason = item.humanFeedbackReason ?? item.statusReason;
  return (
    <div className="proposal-card needs-you-parked" data-testid="parked-entry">
      <div className="proposal-header">
        <Link
          className="proposal-heading"
          to={`${ROUTES.TASKBOARD}/${encodeURIComponent(item.id)}`}
        >
          #{item.id} {item.title}
        </Link>
        <span className="proposal-status">
          {reason ? feedbackReasonLabel(reason) : workItemStatusLabel(item.status)}
        </span>
      </div>
      <p className="proposal-source">
        <time dateTime={entry.at} title={new Date(entry.at).toLocaleString()}>
          {formatRelativeTime(entry.at, Date.now())}
        </time>
      </p>
    </div>
  );
}

/**
 * Everything waiting for a person, newest first: every pending request, shown as its card, and
 * every run parked for them. A repository narrows the list to what concerns it; a request that
 * concerns no work item (a global variable or loop template change a chat or grant asked for) shows under All only.
 */
export default function NeedsYou() {
  const entries = useNeedsYou();
  const [repositories, setRepositories] = useState<Repository[]>([]);
  const [repositoriesLoaded, setRepositoriesLoaded] = useState(false);
  const [repositoriesFailed, setRepositoriesFailed] = useState(false);
  const [repositoryId, setRepositoryId] = useState(ALL);
  // A refusal that took the request off the list (it was decided or went stale first) stays here until dismissed.
  // One that left the request pending is shown on its card and is not kept.
  const [refusals, setRefusals] = useState<Record<string, string>>({});
  const listed = new Set(
    (Array.isArray(entries) ? entries : []).flatMap((e) =>
      e.type === "request" ? [e.request.id] : [],
    ),
  );

  useEffect(() => {
    let active = true;
    repositoryService
      .getEvery()
      .then((list) => {
        if (!active) return;
        setRepositories(list);
        setRepositoriesLoaded(true);
      })
      .catch(() => {
        if (active) setRepositoriesFailed(true);
      });
    return () => {
      active = false;
    };
  }, []);

  const shown = (Array.isArray(entries) ? entries : []).filter(
    (e) => repositoryId === ALL || e.repositoryId === repositoryId,
  );

  return (
    <div className="page-container needs-you">
      <h1 className="page-title">Needs you</h1>
      <label className="needs-you-filter">
        Repository{" "}
        <select value={repositoryId} onChange={(e) => setRepositoryId(e.target.value)}>
          <option value={ALL}>All repositories</option>
          {repositories.map((r) => (
            <option key={r.id} value={r.id}>
              {repositoryName(r.id, repositories, repositoriesLoaded)}
            </option>
          ))}
        </select>
      </label>
      {repositoriesFailed && (
        <p className="needs-you-error" role="alert">
          The repositories could not be read, so the list cannot be narrowed by one.
        </p>
      )}
      {Object.entries(refusals)
        .filter(([id]) => !listed.has(id))
        .map(([id, text]) => (
          <p key={id} className="needs-you-error" role="alert">
            {text}{" "}
            <button
              type="button"
              className="btn btn-sm btn-ghost"
              onClick={() =>
                setRefusals((prev) =>
                  Object.fromEntries(Object.entries(prev).filter(([k]) => k !== id)),
                )
              }
            >
              Dismiss
            </button>
          </p>
        ))}
      {entries === "failed" ? (
        <p className="needs-you-error" role="alert">
          What is waiting for you could not be read. It tries again when something changes.
        </p>
      ) : entries === null ? (
        <p>Loading...</p>
      ) : shown.length === 0 ? (
        <p className="needs-you-empty">Nothing is waiting for you.</p>
      ) : (
        <div className="needs-you-list">
          {shown.map((entry) =>
            entry.type === "request" ? (
              <RequestCard
                key={entry.id}
                request={entry.request}
                repositories={{
                  repositories,
                  loaded: repositoriesLoaded,
                  failed: repositoriesFailed,
                }}
                onSettled={(refusal, decided, stillPending) => {
                  const id = entry.request.id;
                  if (decided || !refusal || stillPending) {
                    setRefusals((prev) =>
                      Object.fromEntries(Object.entries(prev).filter(([k]) => k !== id)),
                    );
                    return;
                  }
                  const text = `${requestKindLabel(entry.request.kind)}: ${refusal}`;
                  setRefusals((prev) => ({ ...prev, [id]: text }));
                }}
              />
            ) : (
              <ParkedEntry key={entry.id} entry={entry} />
            ),
          )}
        </div>
      )}
    </div>
  );
}
