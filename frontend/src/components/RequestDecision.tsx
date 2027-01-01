import { useEffect, useId, useRef, useState, type ReactNode } from "react";
import { useNumberShortcuts } from "../hooks/useNumberShortcuts";
import Icon from "./Icon";
import { confirmToneOf, outputLabel } from "./feedbackAnswers";
import ShortcutMark from "./ShortcutMark";
import type { RequestDraft } from "./requestDrafts";
import type { ApiError } from "../types";

type RejectDraft = Pick<RequestDraft, "reason" | "rejectOpen">;

interface RequestDecisionProps {
  /** Only a pending request offers a decision; an error from one already made stays shown. */
  pending: boolean;
  /** Without it there is no approve button, only Reject. */
  approve?: () => Promise<unknown>;
  reject: (reason: string | undefined) => Promise<unknown>;
  /**
   * Called once an approve or reject has settled, whatever its outcome, so the
   * owner re-reads; with the server's reason when it was refused because the
   * request had been decided or gone stale first, or its gate was not met, and
   * whether the decision landed, and whether a refusal left the request pending (the server
   * sends the request as it now is with a refusal).
   */
  onSettled: (refusal: string | null, decided: boolean, stillPending: boolean) => void;
  /** What the approve button says. */
  approveLabel?: string;
  /** What Approve's number key asks to be confirmed with, after its name; a click approves at once. */
  keyConfirm?: string;
  /** What Approve asks to be confirmed with, on a click too, when approving destroys something. */
  destroys?: string;
  /** What Reject asks to be confirmed with, after its name. */
  rejectConfirm?: string;
  /** What the reason box says before anything is typed. */
  rejectPlaceholder?: string;
  /** The most characters the reason may have; null for no limit. */
  reasonLimit?: number | null;
  /** More actions, after Approve and Reject unless placed first. */
  extraActions?: ReactNode;
  /** Where the extra actions go among Approve and Reject; last by default. */
  extraActionsPlacement?: "first" | "last";
  /** Whether the extra actions only show while it is pending; they do by default. */
  extraActionsOnlyWhilePending?: boolean;
  /** The reason and whether the box is open, from an owner that keeps them; given with `onDraftChange`. */
  draft?: RejectDraft;
  onDraftChange?: (change: Partial<RejectDraft>) => void;
  /** Number Approve and Reject as shown and press them with that key, except while typing. */
  shortcuts?: boolean;
}

// The run feedback buttons say the same, so a person answers a request and a question alike.
const APPROVE = outputLabel("OnSuccess");
const REJECT = outputLabel("OnFailure");

const count = (characters: number) => characters.toLocaleString("en-US");

/** A 409 means it was decided elsewhere first, or could not be done yet: the owner's re-read shows how. */
function isRefusal(err: unknown): boolean {
  return (err as Partial<ApiError> | null)?.status === 409;
}

function failureMessage(err: unknown): string | null {
  if (isRefusal(err)) return null;
  return (err as Partial<ApiError> | null)?.message || "The request failed.";
}

function refusalOf(err: unknown): string | null {
  return isRefusal(err) ? (err as Partial<ApiError>).message || "It was already decided." : null;
}

/** Whether a refusal left the request pending, so it can be decided again. */
function leftPending(err: unknown): boolean {
  const body = (err as Partial<ApiError> | null)?.details as
    | { request?: { state?: string } }
    | undefined;
  return isRefusal(err) && body?.request?.state === "pending";
}

/**
 * Approve (when given), and Reject with an optional reason, for a request a human decides.
 * Reject asks to be confirmed the way the run feedback buttons do. The busy flags and the
 * errors are this component's own, as are the reason being typed and whether the box is open
 * unless the owner keeps them.
 */
export default function RequestDecision({
  pending,
  approve,
  reject,
  onSettled,
  approveLabel = APPROVE,
  keyConfirm,
  destroys,
  rejectConfirm = "It is not done, and whoever asked is told.",
  rejectPlaceholder = "Why not? (optional)",
  reasonLimit = 2000,
  extraActions,
  extraActionsPlacement = "last",
  extraActionsOnlyWhilePending = true,
  draft,
  onDraftChange,
  shortcuts = false,
}: RequestDecisionProps) {
  const [approveBusy, setApproveBusy] = useState(false);
  const [approveError, setApproveError] = useState<string | null>(null);
  const [ownDraft, setOwnDraft] = useState<RejectDraft>({ reason: "", rejectOpen: false });
  const { reason: reasonDraft, rejectOpen } = draft ?? ownDraft;
  const changeDraft =
    onDraftChange ??
    ((change: Partial<RejectDraft>) => setOwnDraft((own) => ({ ...own, ...change })));
  const [rejectBusy, setRejectBusy] = useState(false);
  const [rejectError, setRejectError] = useState<string | null>(null);
  const decisionBusy = approveBusy || rejectBusy;
  // Counted as it is sent. The box takes any length, as a `maxLength` would drop the rest of a paste unsaid.
  const reasonLength = reasonDraft.trim().length;
  const overLimit = reasonLimit !== null && reasonLength > reasonLimit;
  const atLimit = reasonLength === reasonLimit;
  const limitNoteId = useId();
  // A decision that went through; the card may stay until its owner has read again.
  const [landed, setLanded] = useState(false);
  const extra = pending || !extraActionsOnlyWhilePending ? extraActions : null;

  const mountedRef = useRef(true);
  useEffect(() => {
    mountedRef.current = true;
    return () => {
      mountedRef.current = false;
    };
  }, []);

  // The confirmation takes focus when Reject is pressed, as the run feedback's does; not when it is shown
  // already open, which would take the keyboard from a person moving through a list.
  const confirmRef = useRef<HTMLTextAreaElement>(null);
  const focusConfirm = useRef(false);
  useEffect(() => {
    if (!rejectOpen || !focusConfirm.current) return;
    focusConfirm.current = false;
    confirmRef.current?.focus();
  }, [rejectOpen]);

  const approveConfirmRef = useRef<HTMLButtonElement>(null);
  const [approveAsked, setApproveAsked] = useState(false);
  const confirmingApprove = pending && approveAsked;
  // Enter confirms at once, and Escape cancels this alone, before a dialog around it sees the key.
  useEffect(() => {
    if (!confirmingApprove) return;
    approveConfirmRef.current?.focus();
    const onKey = (e: KeyboardEvent) => {
      if (e.key !== "Escape") return;
      e.stopPropagation();
      e.preventDefault();
      setApproveAsked(false);
    };
    window.addEventListener("keydown", onKey, true);
    return () => window.removeEventListener("keydown", onKey, true);
  }, [confirmingApprove]);

  const handleApprove = async (approve: () => Promise<unknown>) => {
    setApproveBusy(true);
    setApproveError(null);
    let refusal: string | null = null;
    let decided = false;
    let stillPending = false;
    try {
      await approve();
      decided = true;
      if (mountedRef.current) setLanded(true);
    } catch (err) {
      refusal = refusalOf(err);
      stillPending = leftPending(err);
      if (mountedRef.current) setApproveError(failureMessage(err));
    }
    // The owner is told even when the card is gone, as a decision that takes the request off its list does.
    if (mountedRef.current) setApproveBusy(false);
    onSettled(refusal, decided, stillPending);
  };

  const handleReject = async () => {
    // A field that loses the keyboard would let what is typed next act as the page's shortcuts.
    confirmRef.current?.focus();
    setRejectBusy(true);
    setRejectError(null);
    const reason = reasonDraft.trim();
    let refusal: string | null = null;
    let decided = false;
    let stillPending = false;
    try {
      await reject(reason || undefined);
      decided = true;
      if (mountedRef.current) setLanded(true);
    } catch (err) {
      refusal = refusalOf(err);
      stillPending = leftPending(err);
      if (mountedRef.current) setRejectError(failureMessage(err));
    }
    if (mountedRef.current) setRejectBusy(false);
    onSettled(refusal, decided, stillPending);
  };

  const openReject = () => {
    focusConfirm.current = true;
    changeDraft({ rejectOpen: true });
  };

  const confirmApprove = () => {
    if (!approve || decisionBusy) return;
    setApproveAsked(false);
    void handleApprove(approve);
  };

  // One confirmation at a time; the reason typed so far is kept.
  const askApprove = () => {
    if (rejectOpen) changeDraft({ rejectOpen: false });
    setApproveAsked(true);
  };
  const approveTone = destroys ? "btn-danger" : confirmToneOf("OnSuccess");
  const approveQuestion = destroys ?? keyConfirm;

  // In the order shown, which is the order their keys count in.
  const answers = [
    ...(pending && approve
      ? [approveQuestion ? askApprove : () => void handleApprove(approve)]
      : []),
    ...(pending && !rejectOpen ? [openReject] : []),
  ];
  const actionsRef = useRef<HTMLDivElement>(null);
  useNumberShortcuts(shortcuts, actionsRef, (index) => {
    if (!decisionBusy && !rejectOpen && !landed) answers[index]?.();
  });
  const numbered = shortcuts && !rejectOpen;
  const rejectIndex = approve ? 1 : 0;

  return (
    <>
      {!confirmingApprove && (pending || extra) && (
        <div ref={actionsRef} className="proposal-actions">
          {extraActionsPlacement === "first" && extra}
          {pending && approve && (
            <button
              type="button"
              className={`btn ${approveTone} btn-sm`}
              onClick={destroys ? askApprove : () => void handleApprove(approve)}
              disabled={decisionBusy}
              aria-keyshortcuts={numbered ? "1" : undefined}
            >
              {numbered && <ShortcutMark index={0} />}
              {approveLabel}
            </button>
          )}
          {pending && !rejectOpen && (
            <button
              type="button"
              className="btn btn-secondary btn-sm"
              onClick={openReject}
              disabled={decisionBusy}
              aria-keyshortcuts={numbered ? String(rejectIndex + 1) : undefined}
            >
              {numbered && <ShortcutMark index={rejectIndex} />}
              {REJECT}
            </button>
          )}
          {extraActionsPlacement === "last" && extra}
        </div>
      )}
      {confirmingApprove && (
        <div className="feedback-confirm" role="dialog" aria-label={`Confirm ${approveLabel}`}>
          <p className="feedback-confirm-text">
            <Icon name="alert" />
            <strong>{approveLabel}?</strong> {approveQuestion}
          </p>
          <div className="proposal-actions">
            <button
              ref={approveConfirmRef}
              type="button"
              className={`btn ${approveTone} btn-sm`}
              // Enter confirms once; a held-down Enter does not.
              onKeyDown={(e) => {
                if (e.key !== "Enter") return;
                e.preventDefault();
                if (!e.repeat) confirmApprove();
              }}
              onClick={confirmApprove}
            >
              {approveLabel}
            </button>
            <button
              type="button"
              className="btn btn-secondary btn-sm"
              onClick={() => setApproveAsked(false)}
            >
              Cancel
            </button>
          </div>
        </div>
      )}
      {pending && rejectOpen && (
        <div className="proposal-reject" role="dialog" aria-label={`Confirm ${REJECT}`}>
          <p className="proposal-reject-text">
            <strong>{REJECT}?</strong> {rejectConfirm}
          </p>
          <textarea
            ref={confirmRef}
            className="feedback-textarea"
            aria-label="Rejection reason (optional)"
            placeholder={rejectPlaceholder}
            value={reasonDraft}
            onChange={(e) => changeDraft({ reason: e.target.value })}
            rows={2}
            readOnly={rejectBusy || landed}
            aria-invalid={overLimit || undefined}
            aria-describedby={overLimit || atLimit ? limitNoteId : undefined}
          />
          {atLimit && (
            <p id={limitNoteId} className="proposal-reject-limit" role="status">
              {count(reasonLength)} of {count(reasonLimit)} characters: the limit is reached.
            </p>
          )}
          {overLimit && (
            <p id={limitNoteId} className="proposal-error" role="alert">
              The reason is {count(reasonLength)} characters and at most {count(reasonLimit)} are
              allowed. Shorten it to reject.
            </p>
          )}
          <div className="proposal-actions">
            <button
              type="button"
              className={`btn ${confirmToneOf("OnFailure")} btn-sm`}
              onClick={() => void handleReject()}
              disabled={decisionBusy || overLimit}
            >
              {REJECT}
            </button>
            <button
              type="button"
              className="btn btn-secondary btn-sm"
              onClick={() => {
                changeDraft({ rejectOpen: false });
                setRejectError(null);
              }}
              disabled={rejectBusy}
            >
              Cancel
            </button>
          </div>
        </div>
      )}
      {approveError && (
        <p className="proposal-error" role="alert">
          {approveError}
        </p>
      )}
      {rejectError && (
        <p className="proposal-error" role="alert">
          {rejectError}
        </p>
      )}
    </>
  );
}
