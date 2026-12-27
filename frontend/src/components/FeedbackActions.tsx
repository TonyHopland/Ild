import { useEffect, useId, useRef, useState, type KeyboardEvent } from "react";
import { isShortcutEvent } from "../utils/keyboard";
import Icon from "./Icon";
import {
  answerStyleOf,
  answerToneOf,
  confirmToneOf,
  outputLabel,
  primaryAnswerOf,
  visibleAnswersOf,
} from "./feedbackAnswers";
import { PR_MERGE } from "../utils/nodeOutputs";

/** The confirmation behind a Merge button: whether to delete the branch, then the merge itself. */
export function MergeConfirm({
  onMerge,
  onCancel,
  busy = false,
}: {
  onMerge: (deleteBranch: boolean) => void;
  onCancel: () => void;
  /** Nothing can be merged just now; the button stays focusable so it keeps focus. */
  busy?: boolean;
}) {
  const [deleteBranch, setDeleteBranch] = useState(true);
  return (
    <div className="merge-confirm" role="dialog" aria-label="Confirm merge">
      <label className="merge-confirm-option">
        <input
          type="checkbox"
          checked={deleteBranch}
          onChange={(e) => setDeleteBranch(e.target.checked)}
        />
        Delete branch after merge
      </label>
      <div className="merge-confirm-actions">
        <button
          type="button"
          className="btn btn-sm btn-primary"
          aria-disabled={busy || undefined}
          onClick={() => {
            if (!busy) onMerge(deleteBranch);
          }}
        >
          Confirm Merge
        </button>
        <button type="button" className="btn btn-sm btn-secondary" onClick={onCancel}>
          Cancel
        </button>
      </div>
    </div>
  );
}

interface FeedbackActionsProps {
  actions: string | null | undefined;
  onApprove: () => void;
  onReject: () => void;
  onEdge: (name: string) => void;
  /**
   * When provided, a Merge button is shown that performs the real remote merge
   * (and optional branch delete) before the loop continues along on_merged, or
   * OnSuccess when that is not wired.
   * Only wired in for PR-awaiting-merge feedback.
   */
  onMerge?: (deleteBranch: boolean) => void;
  /**
   * An answer is in flight, or the answers are held while what they answer is read again: nothing can
   * be sent.
   */
  busy?: boolean;
  /** Names what is being answered. A confirmation still open when it changes is dropped unsent. */
  question?: string;
  /** Whether the parked node offers the output of that name to the person answering. */
  isVisible?: (name: string) => boolean;
  /**
   * Whether the parked node asks the person answering to confirm before taking
   * the output of that name.
   */
  needsConfirm?: (name: string) => boolean;
  /** The "#rrggbb" colour of the button for the output of that name, or null for its tone. */
  colorOf?: (name: string) => string | null;
  /** The feedback box, rendered above the buttons; what it holds is sent with the answer. */
  input?: {
    value: string;
    onChange: (value: string) => void;
    placeholder: string;
    rows: number;
    readOnly?: boolean;
  };
  /**
   * The answers are not known yet. Until they are, the row of buttons keeps the
   * room it will fill, so the thread does not grow beneath the reader.
   */
  answersPending?: boolean;
  /** The parked node's default output, or null when it has none or it is not known yet. */
  defaultOutput?: string | null;
  /** Whether Enter in the feedback box takes the default output, as its button would. */
  submitDefaultOnEnter?: boolean;
  /** A line saying where the run goes when the output of that name is taken, shown under its button. */
  destinationOf?: (name: string) => string;
  /** Number each button 1, 2, 3… in order and press it with that key, except while typing. */
  shortcuts?: boolean;
}

// Tokens in the comma-separated actions string that map to the fixed
// success/failure roles; everything else names one of the node's outputs.
const ROLE_TOKENS = new Set(["OnSuccess", "OnFailure"]);

/**
 * Renders the node's answers as buttons, from the comma-separated
 * <c>humanFeedbackActions</c> on the work item: Approve (OnSuccess), Merge, one
 * per named output, and Reject (OnFailure). Defaults to Approve + Reject when
 * empty. An output the node hides has no button.
 *
 * At most one is primary: the node's default output, else the PR merge; with
 * neither, none is. The default comes first and Reject last. A colour set on an
 * output in the loop editor shows as a dot and border, so the primary stays the
 * obvious choice. An output that asks to confirm swaps the buttons, when
 * pressed, for an inline confirmation.
 * Merge is not an output and is always offered, behind its own confirmation.
 * With submitDefaultOnEnter, Enter in the feedback box presses the default
 * output's button, which is marked ⏎; Shift+Enter still adds a new line.
 */
export default function FeedbackActions({
  actions,
  onApprove,
  onReject,
  onEdge,
  onMerge,
  busy = false,
  question,
  isVisible = () => true,
  needsConfirm,
  colorOf,
  input,
  defaultOutput = null,
  answersPending = false,
  submitDefaultOnEnter = false,
  destinationOf,
  shortcuts = false,
}: FeedbackActionsProps) {
  const idPrefix = useId();
  const inputRef = useRef<HTMLTextAreaElement>(null);
  const confirmRef = useRef<HTMLButtonElement>(null);
  // What is waiting on a confirmation, and for which question: confirming it under another one could
  // send it there.
  const [asked, setAsked] = useState<{ name: string; question: string | undefined } | null>(null);
  const [mergeAsked, setMergeAsked] = useState<{ question: string | undefined } | null>(null);
  const pending = asked && asked.question === question ? asked.name : null;
  const confirmingMerge = mergeAsked !== null && mergeAsked.question === question;
  const setConfirmingMerge = (open: boolean) => setMergeAsked(open ? { question } : null);

  const actionList = visibleAnswersOf(actions, isVisible);

  const customNames = actionList.filter((a) => !ROLE_TOKENS.has(a));

  // Only an output with a button: a default that is hidden or has no edge is not offered.
  const shownDefault =
    defaultOutput !== null && actionList.includes(defaultOutput) ? defaultOutput : null;
  const enterTarget = submitDefaultOnEnter ? shownDefault : null;
  // Primary only by the loop's say: its default output, else the PR merge. With
  // neither, no answer is pushed over the others.
  const primary = primaryAnswerOf(shownDefault, Boolean(onMerge));
  const toneOf = (name: string) => answerToneOf(name, primary);
  const styleOf = (name: string) => answerStyleOf(colorOf?.(name));

  const sendOf = (name: string) =>
    name === "OnSuccess" ? onApprove : name === "OnFailure" ? onReject : () => onEdge(name);

  const answerFor = (name: string) => () => {
    if (needsConfirm?.(name)) setAsked({ name, question });
    else sendOf(name)();
  };

  const onInputKeyDown = (e: KeyboardEvent<HTMLTextAreaElement>) => {
    // Safari ends a composition before the Enter that commits it, which then
    // arrives with isComposing false and only keyCode 229 to tell it apart:
    // https://developer.mozilla.org/en-US/docs/Web/API/Element/keydown_event#keydown_events_with_ime
    const composing = e.nativeEvent.isComposing || e.nativeEvent.keyCode === 229;
    const plainEnter = e.key === "Enter" && !e.shiftKey && !composing && !e.repeat;
    if (!plainEnter || busy || enterTarget === null) return;
    e.preventDefault();
    answerFor(enterTarget)();
  };

  const closeConfirmation = () => {
    setAsked(null);
    inputRef.current?.focus();
  };

  // Read at the press, so what is sent is what this render sends, not what was on offer when asked.
  const confirmPending = () => {
    if (busy || pending === null) return;
    closeConfirmation();
    sendOf(pending)();
  };

  // The confirmation takes focus, so Enter confirms (a held-down Enter does not),
  // and Escape cancels it alone, before the dialog around it sees the key.
  const confirmOpen = pending !== null;
  useEffect(() => {
    if (!confirmOpen) return;
    confirmRef.current?.focus();
    const onKey = (e: globalThis.KeyboardEvent) => {
      if (e.key !== "Escape") return;
      e.stopPropagation();
      e.preventDefault();
      setAsked(null);
      inputRef.current?.focus();
    };
    window.addEventListener("keydown", onKey, true);
    return () => window.removeEventListener("keydown", onKey, true);
  }, [confirmOpen]);

  // Default first, then Approve, Merge and the named outputs in node order, Reject last.
  const order = [
    ...(shownDefault ? [shownDefault] : []),
    ...(actionList.includes("OnSuccess") && shownDefault !== "OnSuccess" ? ["OnSuccess"] : []),
    ...(onMerge ? [PR_MERGE] : []),
    ...customNames.filter((name) => name !== shownDefault),
    ...(actionList.includes("OnFailure") && shownDefault !== "OnFailure" ? ["OnFailure"] : []),
  ];

  const answersRef = useRef<HTMLDivElement>(null);
  const pressRef = useRef<(index: number) => void>(() => {});
  pressRef.current = (index) => {
    const name = order[index];
    if (name === undefined || busy || pending !== null || confirmingMerge) return;
    if (name === PR_MERGE) setConfirmingMerge(true);
    else answerFor(name)();
  };
  useEffect(() => {
    if (!shortcuts) return;
    const onKey = (e: globalThis.KeyboardEvent) => {
      if (!isShortcutEvent(e, answersRef.current) || !/^[1-9]$/.test(e.key)) return;
      e.preventDefault();
      pressRef.current(Number(e.key) - 1);
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [shortcuts]);

  const hintOf = (name: string) => {
    const index = order.indexOf(name);
    return shortcuts && index >= 0 && index < 9 ? (
      <kbd className="feedback-shortcut-mark" aria-hidden="true">
        {index + 1}
      </kbd>
    ) : null;
  };
  const textOf = (name: string, label: string) => {
    const destination = destinationOf?.(name);
    return destination ? (
      <span className="feedback-answer-text">
        <span>{label}</span>
        <span id={`${idPrefix}${order.indexOf(name)}`} className="feedback-answer-destination">
          {destination}
        </span>
      </span>
    ) : (
      label
    );
  };

  // The name stays the label; where the run goes is its description.
  const describedBy = (name: string, label: string) =>
    destinationOf
      ? { "aria-label": label, "aria-describedby": `${idPrefix}${order.indexOf(name)}` }
      : undefined;

  const button = (name: string) => {
    if (name === PR_MERGE)
      return (
        <button
          key={PR_MERGE}
          type="button"
          className={`btn btn-sm ${toneOf(PR_MERGE)}`}
          onClick={() => setConfirmingMerge(true)}
          disabled={busy}
          aria-keyshortcuts={shortcuts ? String(order.indexOf(PR_MERGE) + 1) : undefined}
          {...describedBy(PR_MERGE, "Merge")}
        >
          {hintOf(PR_MERGE)}
          {textOf(PR_MERGE, "Merge")}
        </button>
      );
    const style = styleOf(name);
    return (
      <button
        key={name}
        type="button"
        className={`btn btn-sm ${toneOf(name)}${style ? " has-output-color" : ""}`}
        style={style}
        onClick={answerFor(name)}
        disabled={busy}
        aria-keyshortcuts={enterTarget === name ? "Enter" : undefined}
        {...describedBy(name, outputLabel(name))}
      >
        {hintOf(name)}
        {style && <span className="output-color-dot" aria-hidden="true" />}
        {textOf(name, outputLabel(name))}
        {name === enterTarget && (
          <kbd className="feedback-enter-mark" aria-hidden="true">
            ⏎
          </kbd>
        )}
      </button>
    );
  };

  return (
    <>
      {input && (
        <textarea
          ref={inputRef}
          className="feedback-textarea"
          value={input.value}
          onChange={(e) => input.onChange(e.target.value)}
          onKeyDown={onInputKeyDown}
          placeholder={input.placeholder}
          rows={input.rows}
          readOnly={input.readOnly}
        />
      )}
      {pending !== null ? (
        <div
          className="feedback-confirm"
          role="dialog"
          aria-label={`Confirm ${outputLabel(pending)}`}
        >
          <p className="feedback-confirm-text">
            <Icon name="alert" />
            <strong>{outputLabel(pending)}?</strong> The run moves on as soon as you confirm.
          </p>
          <div className="feedback-actions">
            <button
              ref={confirmRef}
              type="button"
              className={`btn ${confirmToneOf(pending)}${styleOf(pending) ? " has-output-color" : ""}`}
              style={styleOf(pending)}
              aria-disabled={busy || undefined}
              // Enter confirms once; a held-down Enter does not.
              onKeyDown={(e) => {
                if (e.key !== "Enter") return;
                e.preventDefault();
                if (!e.repeat) confirmPending();
              }}
              onClick={confirmPending}
            >
              {styleOf(pending) && <span className="output-color-dot" aria-hidden="true" />}
              {outputLabel(pending)}
            </button>
            <button type="button" className="btn btn-secondary" onClick={closeConfirmation}>
              Cancel
            </button>
          </div>
        </div>
      ) : (
        <div ref={answersRef} className="feedback-actions">
          {order.map(button)}
          {answersPending && order.length === 0 && (
            <span
              className="btn btn-sm feedback-actions-pending"
              role="status"
              aria-label="Loading answers"
            >
              {"\u00a0"}
            </span>
          )}
          {onMerge && confirmingMerge && (
            <MergeConfirm
              busy={busy}
              onMerge={(deleteBranch) => {
                setConfirmingMerge(false);
                onMerge(deleteBranch);
              }}
              onCancel={() => setConfirmingMerge(false)}
            />
          )}
        </div>
      )}
    </>
  );
}
