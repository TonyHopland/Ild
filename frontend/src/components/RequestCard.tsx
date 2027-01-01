import { useEffect, useId, useRef, useState, useSyncExternalStore } from "react";
import { Link } from "react-router";
import { requestService } from "../services/requests";
import RelativeTime from "./RelativeTime";
import { requesterOf, requestKindLabel, requestSubjectOf } from "../utils/requests";
import RequestDecision from "./RequestDecision";
import { openPrPayloadOf, slotOf, type RepositoryLookup } from "./RequestContent";
import OpenPrEditForm from "./OpenPrEditForm";
import { RequestDrafts } from "./requestDrafts";
import type { AiRequest, OpenPrEdit } from "../types";
import "./RequestCard.css";

export interface RequestCardProps {
  request: AiRequest;
  /**
   * Called once an approve or reject has settled, whatever its outcome, for an owner that re-reads;
   * with the server's reason when it was refused (decided or gone stale first, or not doable yet)
   * and whether the decision landed, and whether a refusal left the request pending.
   */
  onSettled?: (refusal: string | null, decided: boolean, stillPending: boolean) => void;
  /**
   * Whether a pending request can still be decided here; false shows it without buttons, as for a
   * suggested answer to a question the run has since left, which could only be refused.
   */
  decidable?: boolean;
  /** Given while this card is the one to show: called with the card once it is on the page. */
  reveal?: (card: HTMLElement) => void;
  /** A new value calls `reveal` again. */
  revealKey?: number;
  /** The repositories the owner has already read, for a card that names one; it reads them itself without. */
  repositories?: RepositoryLookup;
  /** Whether the work item is already the page's subject (its Action tab): the type leads and the item is not named. */
  itemKnown?: boolean;
  /** The outputs the waiting node is connected through, for a suggested answer; it warns when the answer is not one of them. */
  connectedOutputs?: readonly string[];
  /** Keeps what is typed here past this card, for an owner that shows it again; the card keeps its own without. */
  drafts?: RequestDrafts;
  /** Number the answers and press them with those keys; only for a page that shows one card at a time. */
  shortcuts?: boolean;
}

const STATE_LABELS: Record<string, string> = {
  pending: "Pending",
  approved: "Approved",
  rejected: "Rejected",
  stale: "Stale",
  withdrawn: "Withdrawn",
};

/** The state as the card shows it: a request its requester replaced is Superseded, not just Stale. */
function displayStateOf(request: AiRequest): string {
  return request.superseded ? "superseded" : request.state;
}

/** How it ended, once it is no longer pending: who decided and why, or why it was not done. */
function FinalState({ request, outcome }: { request: AiRequest; outcome?: React.ReactNode }) {
  const who = request.decidedBy?.name;
  switch (displayStateOf(request)) {
    case "approved":
      return (
        <p className="proposal-reason">
          Approved{who ? ` by ${who}` : ""}
          {request.decidedAt && (
            <>
              {" "}
              <RelativeTime at={request.decidedAt} />
            </>
          )}
          {outcome && <>. {outcome}</>}
        </p>
      );
    case "rejected":
      return (
        <p className="proposal-reason">
          Rejected{who ? ` by ${who}` : ""}
          {request.reason ? `: ${request.reason}` : ""}
        </p>
      );
    case "superseded":
      return (
        <p className="proposal-reason">
          Not done. A newer request from the same source replaced this one.
        </p>
      );
    case "stale":
      return (
        <p className="proposal-reason">
          Not done. {request.failureMessage ?? request.reason ?? "It no longer applies."}
        </p>
      );
    case "withdrawn":
      return <p className="proposal-reason">Withdrawn by whoever asked. Nothing was done.</p>;
    default:
      return null;
  }
}

/**
 * One request an AI made and a person decides, whatever its kind: what is asked, who asked and
 * when, the content the kind fills in, Approve and Reject with an optional reason, and once
 * decided how it ended and who decided. A request that could not be done yet stays pending with
 * the reason shown.
 */
export default function RequestCard({
  request,
  onSettled,
  reveal,
  revealKey,
  decidable = true,
  repositories,
  itemKnown = false,
  connectedOutputs,
  drafts,
  shortcuts,
}: RequestCardProps) {
  const state = displayStateOf(request);
  const slot = slotOf(request, repositories, connectedOutputs);
  const requester = requesterOf(request);
  const subject = requestSubjectOf(request, itemKnown);
  // What the person is making of this request; a refresh of the same request keeps it.
  const [ownDrafts] = useState(() => new RequestDrafts());
  const store = drafts ?? ownDrafts;
  const draft = useSyncExternalStore(store.subscribe, () => store.read(request.id));
  // A request that went stale says so itself; one still pending needs why the decision was refused.
  const { refusal } = draft;
  const setEdit = (edit: OpenPrEdit | null) => store.update(request.id, { edit });
  const asked = request.kind === "openPr" ? openPrPayloadOf(request) : null;
  const editing = asked !== null && request.state === "pending" && decidable ? draft.edit : null;
  const edited =
    editing !== null &&
    (editing.title !== (asked?.title ?? "") || editing.description !== (asked?.body ?? ""));

  // Once each time the card starts being the one to show, and per new key, not on every render.
  const cardRef = useRef<HTMLDivElement>(null);
  const titleId = useId();
  const revealedRef = useRef<{ key: number | undefined } | null>(null);
  useEffect(() => {
    if (!reveal) {
      revealedRef.current = null;
      return;
    }
    const revealed = revealedRef.current;
    if (!cardRef.current || (revealed && (revealKey === undefined || revealKey === revealed.key)))
      return;
    revealedRef.current = { key: revealKey };
    reveal(cardRef.current);
  }, [reveal, revealKey]);

  return (
    <div
      ref={cardRef}
      className={`proposal-card proposal-card--${state}`}
      data-testid="request-card"
      data-request-kind={request.kind}
      role="group"
      aria-labelledby={titleId}
      tabIndex={-1}
    >
      <div className="proposal-header">
        <div className="proposal-title" id={titleId}>
          <span className={subject ? "proposal-kind" : "proposal-heading"}>
            {requestKindLabel(request.kind)}
          </span>
          {subject &&
            (subject.to ? (
              <Link className="proposal-heading" to={subject.to}>
                {subject.text}
              </Link>
            ) : (
              <span className="proposal-heading">{subject.text}</span>
            ))}
        </div>
        <span className={`proposal-status proposal-status--${state}`}>
          {request.superseded ? "Superseded" : (STATE_LABELS[request.state] ?? request.state)}
        </span>
      </div>

      <p className="proposal-source" data-testid="request-source">
        Asked by {requester.to ? <Link to={requester.to}>{requester.text}</Link> : requester.text}{" "}
        <RelativeTime at={request.createdAt} />
      </p>

      {editing && asked ? (
        <OpenPrEditForm
          branch={asked.branch ?? ""}
          target={asked.target ?? ""}
          draft={editing}
          onChange={setEdit}
        />
      ) : (
        slot.content
      )}

      <FinalState request={request} outcome={slot.outcome} />
      {state === "pending" && refusal && (
        <p className="proposal-error" role="alert">
          {refusal}
        </p>
      )}

      <RequestDecision
        pending={request.state === "pending" && decidable}
        approve={() =>
          edited && editing
            ? requestService.approve(request.id, {
                title: editing.title,
                description: editing.description,
              })
            : requestService.approve(request.id)
        }
        reject={(reason) => {
          store.hold(request.id);
          return requestService.reject(request.id, reason);
        }}
        reasonLimit={request.kind === "openPr" ? null : undefined}
        approveLabel={slot.approveLabel}
        keyConfirm={slot.keyConfirm}
        rejectConfirm={slot.rejectConfirm}
        rejectPlaceholder={slot.rejectPlaceholder}
        extraActions={
          asked ? (
            editing ? (
              <button
                type="button"
                className="btn btn-secondary btn-sm"
                onClick={() => setEdit(null)}
              >
                Discard edits
              </button>
            ) : (
              <button
                type="button"
                className="btn btn-secondary btn-sm"
                onClick={() => setEdit({ title: asked.title ?? "", description: asked.body ?? "" })}
              >
                Edit
              </button>
            )
          ) : (
            slot.extraActions
          )
        }
        shortcuts={shortcuts}
        draft={draft}
        onDraftChange={(change) => store.update(request.id, change)}
        onSettled={(reason, decided, stillPending) => {
          store.settle(request.id, !decided && (reason === null || stillPending));
          store.update(request.id, { refusal: reason });
          onSettled?.(reason, decided, stillPending);
        }}
      />
    </div>
  );
}
