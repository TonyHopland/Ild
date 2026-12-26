import { useState } from "react";
import { WorkItemStatus, type ClaimHolder, type ClaimLapse, type WorkItem } from "../../types";
import { useNow } from "../../hooks/useNow";
import { errorMessage } from "../../utils/errorMessage";
import { claimedBy, itemUrlOn, lapseReason, stoppedAnswering } from "../../utils/claim";
import { formatRelativeTime, formatTimeUntil } from "../../utils/relativeTime";
import "./ClaimNotice.css";

const TICK_MS = 15_000;

/** Which other ILD works on the item, and why nothing can be changed here meanwhile. */
export function HeldNotice({ holder, itemId }: { holder: ClaimHolder; itemId: string }) {
  const now = useNow(TICK_MS);
  const url = itemUrlOn(holder, itemId);
  return (
    <div className="claim-notice" role="note">
      <p>
        <strong>
          {url ? (
            <>
              Claimed by{" "}
              <a href={url} target="_blank" rel="noopener noreferrer">
                {holder.name}
              </a>
            </>
          ) : (
            claimedBy(holder.name)
          )}
        </strong>
        {holder.lastSeenAt && (
          <>
            , last seen{" "}
            <time dateTime={holder.lastSeenAt} title={new Date(holder.lastSeenAt).toLocaleString()}>
              {formatRelativeTime(holder.lastSeenAt, now)}
            </time>
          </>
        )}
      </p>
      <p>
        You can read it here, but not change it.
        {holder.expiresAt && (
          <>
            {" "}
            If {holder.name} stays silent, it becomes free{" "}
            <time dateTime={holder.expiresAt} title={new Date(holder.expiresAt).toLocaleString()}>
              {formatTimeUntil(holder.expiresAt, now)}
            </time>
            .
          </>
        )}
      </p>
    </div>
  );
}

function PullRequestLink({ url }: { url: string }) {
  return (
    <a href={url} target="_blank" rel="noopener noreferrer">
      {url}
    </a>
  );
}

/** The text with its web addresses as links, without the punctuation that ends the sentence. */
function LinkedText({ text }: { text: string }) {
  return text
    .split(/(https?:\/\/\S*[^\s.,;:!?)])/)
    .map((part, i) => (i % 2 ? <PullRequestLink key={i} url={part} /> : part));
}

const WAYS_ON = [
  { status: WorkItemStatus.WorkQueue, label: "Requeue", className: "btn-primary" },
  { status: WorkItemStatus.Backlog, label: "Move to Backlog", className: "btn-secondary" },
  { status: WorkItemStatus.Done, label: "Mark as Done", className: "btn-secondary" },
] as const;

/**
 * The item's ILD stopped answering: what the item waited for, and while it waits for a person the ways
 * on, which need no run on this ILD.
 */
export function LapseNotice({
  item,
  lapse,
  onMove,
}: {
  item: WorkItem;
  lapse: ClaimLapse;
  /** Moves the item and brings the view up to date; rejects with the server's refusal. */
  onMove: (status: WorkItemStatus) => Promise<unknown>;
}) {
  const [moving, setMoving] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const waiting = item.status === WorkItemStatus.HumanFeedback;
  const reason = lapseReason(item, lapse);
  const pullRequests = (item.pullRequests ?? []).filter(
    (pr) => !pr.merged && !reason?.includes(pr.url),
  );

  const move = async (status: WorkItemStatus) => {
    setMoving(true);
    setError(null);
    try {
      await onMove(status);
    } catch (e) {
      setError(errorMessage(e, "Could not move it."));
    } finally {
      setMoving(false);
    }
  };

  return (
    <div className={`claim-notice${waiting ? " claim-notice--lapsed" : ""}`} role="note">
      <p>
        <strong>{stoppedAnswering(lapse)}</strong>
        {!waiting && ", so the item is back in the queue"}
      </p>
      {waiting && reason && (
        <p>
          <LinkedText text={reason} />
        </p>
      )}
      {waiting &&
        pullRequests.map((pr) => (
          <p key={pr.url}>
            Pull request: <PullRequestLink url={pr.url} />
          </p>
        ))}
      {waiting && (
        <div className="claim-notice-actions">
          {WAYS_ON.map(({ status, label, className }) => (
            <button
              key={status}
              type="button"
              className={`btn btn-sm ${className}`}
              disabled={moving}
              onClick={() => void move(status)}
            >
              {label}
            </button>
          ))}
        </div>
      )}
      {error && (
        <p className="claim-notice-error" role="alert">
          {error}
        </p>
      )}
    </div>
  );
}
