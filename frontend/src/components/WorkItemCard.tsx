import { useNow } from "../hooks/useNow";
import { WorkItem, WorkItemPermissions, WorkItemStatus } from "../types";
import { permissionStateLabel } from "../utils/permissions";
import { makeLoopTagMatcher, parseTags } from "../utils/workItemJson";
import { formatDurationMs } from "../utils/duration";
import { prStatusBadges } from "../utils/prStatusBadges";
import { claimedBy, holderElsewhere, lapseOf, stoppedAnswering } from "../utils/claim";
import { formatRelativeTime, formatTimeUntil } from "../utils/relativeTime";
import Icon from "./Icon";
import {
  feedbackReasonLabel,
  feedbackReasonTone,
  pillClass,
  queueStatusPill,
  workItemStatusLabel,
  FEEDBACK_REASON,
} from "../utils/labels";

/** The drag data type a card carries its id under, so a column can tell a card's drag from a file's. */
export const WORK_ITEM_DRAG_TYPE = "application/x-ild-work-item";

/** Three missed heartbeats. */
const SILENT_MS = 3 * 60_000;

interface WorkItemCardProps {
  workItem: WorkItem;
  onClick?: (workItem: WorkItem) => void;
  onMove?: (workItem: WorkItem, direction: "prev" | "next") => void;
  onDragStart?: (workItem: WorkItem) => void;
  /** Loop template names, used to mark tags that resolve to a loop. */
  loopTemplateNames?: string[];
  repositoryName?: string;
  /** The repository's default permissions: Merge and Open PR show on the card when the item's differ. */
  defaultPermissions?: WorkItemPermissions;
  /** Marks the edge a card dragged over the column would be dropped at. */
  dropEdge?: "above" | "below";
  /** Whether the scheduler is paused; undefined until it has been read. */
  schedulerPaused?: boolean;
}

/** The corner dot for the preview's overall state; null when nothing is running or broken. */
function previewDotFor(
  state: string | undefined,
): { tone: "green" | "amber" | "red"; label: string } | null {
  switch (state) {
    case "running":
      return { tone: "green", label: "Preview is running" };
    case "starting":
      return { tone: "amber", label: "Preview is starting" };
    case "partial":
      return { tone: "amber", label: "Preview is partially running" };
    case "failed":
      return { tone: "red", label: "Preview has a failed service" };
    default:
      return null;
  }
}

export default function WorkItemCard({
  workItem,
  onClick,
  onMove,
  onDragStart,
  loopTemplateNames = [],
  repositoryName,
  defaultPermissions,
  dropEdge,
  schedulerPaused,
}: WorkItemCardProps) {
  const { loopName } = workItem;
  const isLoopTag = makeLoopTagMatcher(loopName ? [loopName] : loopTemplateNames);
  const tags = parseTags(workItem);
  // A renamed loop is under no tag.
  const chips = loopName && !tags.some(isLoopTag) ? [loopName, ...tags] : tags;
  const holder = holderElsewhere(workItem);
  const lapse = workItem.status === WorkItemStatus.HumanFeedback ? lapseOf(workItem) : null;
  const claimLabel = holder ? claimedBy(holder.name) : lapse ? stoppedAnswering(lapse) : null;
  const handleDragStart = (e: React.DragEvent) => {
    e.dataTransfer.effectAllowed = "move";
    e.dataTransfer.setData(WORK_ITEM_DRAG_TYPE, workItem.id);
    e.dataTransfer.setData("text/plain", workItem.id);
    onDragStart?.(workItem);
  };

  const handleClick = () => {
    onClick?.(workItem);
  };

  const handleKeyDown = (e: React.KeyboardEvent) => {
    if (e.key === "ArrowRight") {
      e.preventDefault();
      onMove?.(workItem, "next");
    } else if (e.key === "ArrowLeft") {
      e.preventDefault();
      onMove?.(workItem, "prev");
    } else if (e.key === "Enter" || e.key === " ") {
      e.preventDefault();
      onClick?.(workItem);
    }
  };

  // Running cards surface the current step and a live-ticking elapsed time so
  // the board gives a fast overview of in-flight work without opening each item.
  const isRunning = workItem.status === WorkItemStatus.Running && !holder;
  const startedAtMs = workItem.startedAt ? new Date(workItem.startedAt).getTime() : null;

  const now = useNow(isRunning && startedAtMs !== null ? 1000 : null);

  const seenNow = useNow(holder ? 15_000 : null);

  const elapsed = startedAtMs !== null ? formatDurationMs(now - startedAtMs) : null;
  const stepLabel = workItem.preparingContainer ? "Preparing container" : workItem.currentNodeLabel;
  const showRunningMeta = isRunning && (Boolean(stepLabel) || elapsed !== null);

  // While parked at a PR node, surface the same CI/review/merge tags the detail
  // dialog's PR view shows so the board gives a fast read on the PR's state.
  const prBadges =
    !claimLabel &&
    workItem.status === WorkItemStatus.HumanFeedback &&
    workItem.humanFeedbackReason === FEEDBACK_REASON.PrAwaitingMerge &&
    workItem.prStatus
      ? prStatusBadges(workItem.prStatus)
      : [];

  // Those badges are gated on the item being parked at a PR node, so without
  // this a card loses every trace of its PRs the moment the run finishes and it
  // lands in Done. The count, not just a marker: a retried item opens one PR per
  // run (ADR-0008) and the board should say how many there were (WI-203).
  const prCount = workItem.pullRequests?.length ?? 0;
  const requestCount = holder ? 0 : (workItem.pendingRequestCount ?? 0);
  const requestLabel = requestCount === 1 ? "1 request" : `${requestCount} requests`;
  // Only a departure from the repository's default, so a board of ordinary items stays plain.
  const permissionLabels = defaultPermissions
    ? (
        [
          ["Open PR", "openPr"],
          ["Merge PR", "merge"],
        ] as const
      )
        .filter(
          ([, key]) =>
            workItem.permissions && workItem.permissions[key] !== defaultPermissions[key],
        )
        .map(([label, key]) => `${label}: ${permissionStateLabel(workItem.permissions![key])}`)
    : [];
  const queuePill = queueStatusPill(workItem, schedulerPaused);
  const statusLabel = workItemStatusLabel(workItem.status);
  const previewDot = previewDotFor(workItem.previewState);
  // The card's label replaces its content for a screen reader, so it names why the item waits.
  const waiting = queuePill && queuePill.label !== statusLabel ? `, ${queuePill.label}` : "";

  // Until it has missed a few heartbeats, its ILD is at work and the item is not about to be free.
  const silent = !!holder?.lastSeenAt && seenNow - Date.parse(holder.lastSeenAt) >= SILENT_MS;

  return (
    <div
      className={`work-item-card${queuePill?.held || holder ? " work-item-card--held" : ""}${
        holder ? " work-item-card--elsewhere" : ""
      }${dropEdge ? ` work-item-card--drop-${dropEdge}` : ""}`}
      data-work-item-id={workItem.id}
      draggable={!holder}
      onDragStart={handleDragStart}
      onClick={handleClick}
      onKeyDown={handleKeyDown}
      role="button"
      tabIndex={0}
      aria-label={`${workItem.title}, status ${statusLabel}${workItem.preparingContainer ? ", preparing container" : ""}${waiting}${claimLabel ? `, ${claimLabel}` : ""}.${holder ? "" : " Use left and right arrow keys to move between columns."}`}
    >
      {previewDot && (
        <span
          className={`qa-active-dot qa-active-dot--${previewDot.tone}`}
          role="img"
          aria-label={previewDot.label}
          title={previewDot.label}
        />
      )}
      <div className="work-item-id">
        <span>#{workItem.id}</span>
        {repositoryName && (
          <span className="work-item-repository" title={`Repository: ${repositoryName}`}>
            {repositoryName}
          </span>
        )}
      </div>
      <h4 className="work-item-title">{workItem.title}</h4>
      {/* Why the item waits on a person, in the same words and colours as the
          work item dialog: amber needs input, red failed, blue awaits a merge. */}
      {claimLabel && (
        <div className="work-item-claim">
          <span className={`${pillClass(holder ? "info" : "attention")} work-item-claim-pill`}>
            {claimLabel}
          </span>
          {holder?.lastSeenAt && (
            <span>
              Last seen {formatRelativeTime(holder.lastSeenAt, seenNow)}
              {silent && holder.expiresAt && `, free ${formatTimeUntil(holder.expiresAt, seenNow)}`}
            </span>
          )}
        </div>
      )}
      {workItem.status === WorkItemStatus.HumanFeedback &&
        workItem.humanFeedbackReason &&
        !claimLabel && (
          <div className="human-feedback-badge">
            <span
              className={`${pillClass(feedbackReasonTone(workItem.humanFeedbackReason))} pill-dot`}
            >
              {feedbackReasonLabel(workItem.humanFeedbackReason)}
            </span>
          </div>
        )}
      {queuePill && (
        <div className="work-item-queue-status">
          <span className={`${pillClass(queuePill.tone)} pill-dot`}>{queuePill.label}</span>
        </div>
      )}
      {prBadges.length > 0 && (
        <div className="work-item-pr-badges">
          {prBadges.map((badge) => (
            <span key={badge.label} className={`preview-state preview-state--${badge.tone}`}>
              {badge.label}
            </span>
          ))}
        </div>
      )}
      {permissionLabels.length > 0 && (
        <div
          className="work-item-permissions"
          title="Differs from the repository's default permissions"
        >
          {permissionLabels.map((label) => (
            <span key={label}>{label}</span>
          ))}
        </div>
      )}
      {prCount > 0 && (
        <div className="work-item-pr-history" title="Pull requests opened for this item">
          {prCount === 1 ? "1 PR" : `${prCount} PRs`}
        </div>
      )}
      {requestCount > 0 && (
        <div className="work-item-requests" title={`${requestLabel} waiting for you`}>
          {requestLabel}
        </div>
      )}
      {showRunningMeta && (
        <div className="work-item-running-meta">
          {stepLabel && (
            <span className="work-item-step" title="Current step">
              <span className="work-item-step-dot" aria-hidden="true" />
              <span className="work-item-step-label" title={stepLabel}>
                {stepLabel}
              </span>
            </span>
          )}
          {elapsed && (
            <span
              className="work-item-elapsed"
              title="Time elapsed since start"
              aria-label={`Running for ${elapsed}`}
            >
              {elapsed}
            </span>
          )}
        </div>
      )}
      <div className="work-item-tags">
        {chips.map((label) => (
          <span
            key={label}
            className={`work-item-tag${isLoopTag(label) ? " work-item-tag--loop" : ""}`}
            title={isLoopTag(label) ? `Runs the ${label} loop` : undefined}
          >
            {isLoopTag(label) && <Icon name="loop" size={11} />}
            {label}
          </span>
        ))}
      </div>
      <style href="work-item-card" precedence="default">{`
        .work-item-card {
          background-color: var(--surface-2);
          border-radius: var(--radius);
          padding: 10px 12px;
          cursor: grab;
          transition: transform 0.1s ease, box-shadow 0.1s ease, border-color 0.1s ease;
          border: 1px solid var(--border);
          position: relative;
        }

        .work-item-card:hover {
          border-color: var(--border-strong);
        }

        .work-item-card:hover {
          transform: translateY(-1px);
          box-shadow: 0 2px 8px var(--shadow-color);
        }

        .work-item-card:active {
          cursor: grabbing;
        }

        .work-item-card--drop-above::before,
        .work-item-card--drop-below::after {
          content: "";
          position: absolute;
          left: 0;
          right: 0;
          height: 2px;
          border-radius: 1px;
          background-color: var(--accent);
          pointer-events: none;
        }

        .work-item-card--drop-above::before {
          top: calc(-0.25rem - 2px);
        }

        .work-item-card--drop-below::after {
          bottom: calc(-0.25rem - 2px);
        }

        .work-item-title {
          font-size: 0.875rem;
          font-weight: 500;
          color: var(--text);
          margin-bottom: 0.25rem;
          line-height: 1.4;
          overflow-wrap: anywhere;
        }

        .work-item-id {
          display: flex;
          align-items: baseline;
          gap: 0.5rem;
          min-width: 0;
          padding-right: 1rem;
          font-size: 0.7rem;
          color: var(--text-3);
          margin-bottom: 0.35rem;
          letter-spacing: 0.04em;
        }

        .work-item-repository {
          min-width: 0;
          overflow: hidden;
          text-overflow: ellipsis;
          white-space: nowrap;
          color: var(--text-2);
        }

        .human-feedback-badge {
          margin-bottom: 0.375rem;
        }

        .work-item-queue-status {
          margin-bottom: 0.375rem;
        }

        /* The repository hold's reason and a loop's name are long for a narrow column. */
        .work-item-queue-status .pill {
          border-radius: 12px;
          white-space: normal;
          overflow-wrap: anywhere;
        }

        /* A Ready item that cannot start yet steps back, so the ones about to start
           stand out; its text keeps its contrast. */
        .work-item-card--held {
          background-color: var(--surface);
          border-style: dashed;
        }

        .work-item-card--elsewhere {
          cursor: pointer;
        }

        .work-item-claim {
          display: flex;
          flex-direction: column;
          align-items: flex-start;
          gap: 0.125rem;
          margin-bottom: 0.375rem;
          font-size: var(--fs-xs);
          color: var(--text-2);
        }

        .work-item-claim .work-item-claim-pill {
          border-radius: 12px;
          white-space: normal;
          overflow-wrap: anywhere;
        }

        .work-item-card--held .work-item-title {
          color: var(--text-2);
        }

        .work-item-pr-badges {
          display: flex;
          flex-wrap: wrap;
          gap: 0.25rem;
          margin-bottom: 0.375rem;
        }

        .work-item-pr-history {
          display: inline-block;
          font-size: 0.675rem;
          padding: 0.1rem 0.4rem;
          margin-bottom: 0.375rem;
          border-radius: 0.25rem;
          background-color: var(--info-soft);
          color: var(--info-text);
        }

        .work-item-permissions {
          display: flex;
          flex-wrap: wrap;
          gap: 0.25rem;
          margin-bottom: 0.375rem;
          font-size: 0.675rem;
          color: var(--attention-text);
        }

        .work-item-permissions span {
          padding: 0.1rem 0.4rem;
          border-radius: 0.25rem;
          background-color: var(--attention-soft);
        }

        .work-item-requests {
          display: inline-block;
          font-size: 0.675rem;
          padding: 0.1rem 0.4rem;
          margin-bottom: 0.375rem;
          border-radius: 0.25rem;
          background-color: var(--attention-soft);
          color: var(--attention-text);
        }

        .work-item-pr-history + .work-item-requests {
          margin-left: 0.25rem;
        }

        .work-item-running-meta {
          display: flex;
          align-items: center;
          justify-content: space-between;
          gap: 0.5rem;
          margin-bottom: 0.375rem;
        }

        .work-item-step {
          display: inline-flex;
          align-items: center;
          gap: 0.35rem;
          min-width: 0;
          font-size: 0.7rem;
          color: var(--text-2);
        }

        .work-item-step-dot {
          flex-shrink: 0;
          width: 6px;
          height: 6px;
          border-radius: 50%;
          background-color: var(--accent);
        }

        .work-item-step-label {
          overflow: hidden;
          text-overflow: ellipsis;
          white-space: nowrap;
        }

        .work-item-elapsed {
          flex-shrink: 0;
          font-size: 0.7rem;
          color: var(--text-3);
          font-variant-numeric: tabular-nums;
        }

        .work-item-tags {
          display: flex;
          flex-wrap: wrap;
          gap: 0.25rem;
        }

        .work-item-tag {
          display: inline-flex;
          align-items: center;
          gap: 4px;
          font-size: var(--fs-xs);
          padding: 1px 8px;
          background-color: var(--surface-3);
          border-radius: 999px;
          color: var(--text-2);
        }

        /* Tags that name a loop template carry the loop icon and the accent tint,
           so they read as "runs this loop" without a legend. */
        .work-item-tag--loop {
          background-color: var(--accent-soft);
          color: var(--loop-tag-text);
        }

        .qa-active-dot {
          position: absolute;
          top: 0.5rem;
          right: 0.5rem;
          width: 8px;
          height: 8px;
          border-radius: 50%;
          background-color: var(--success);
          box-shadow: 0 0 4px color-mix(in srgb, var(--success) 60%, transparent);
        }

        .qa-active-dot--amber {
          background-color: var(--attention);
          box-shadow: 0 0 4px color-mix(in srgb, var(--attention) 60%, transparent);
        }

        .qa-active-dot--red {
          background-color: var(--danger);
          box-shadow: 0 0 4px color-mix(in srgb, var(--danger) 60%, transparent);
        }

      `}</style>
    </div>
  );
}
