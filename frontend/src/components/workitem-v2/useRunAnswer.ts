import { useState, useEffect, useRef, useSyncExternalStore } from "react";
import type { ApiError, WorkItem } from "../../types";
import { useLatest } from "../../hooks/useLatest";
import { workItemService } from "../../services/auth";
import { holderElsewhere } from "../../utils/claim";
import { IDLE_REPLY, type AnswerDrafts, type DraftReply, type Undelivered } from "./answerDrafts";

/** A person's answer to one run: what they typed, whether it is on its way, and why it was refused. */
export interface Reply extends DraftReply {
  forRun: string | null;
}

const idleReply = (forRun: string | null): Reply => ({ forRun, ...IDLE_REPLY });

const visitKey = (runId: string, runNodeId: string) => `${runId}|${runNodeId}`;

const unchanging = () => () => {};
const noVersion = () => 0;

/**
 * A person's answer to the run a work item is parked on. Each answer is sent once and settles only the run it was sent to.
 * `refreshView` brings the view up to date after an answer, and says whether it could.
 */
export function useRunAnswer(
  workItem: WorkItem | null,
  whileBusy: <T>(act: () => Promise<T>) => Promise<T>,
  refreshView: () => Promise<boolean>,
  drafts?: AnswerDrafts,
) {
  // A reply belongs to the run it answers: its draft, wait and error are kept
  // with that run's id and shown for no other. A new latest run starts afresh.
  const [reply, setReply] = useState<Reply>(() => idleReply(workItem?.latestLoopRunId ?? null));
  // The answer buttons render disabled while one is in flight, but only once
  // this render has happened. The guard is a ref because "each answer is sent
  // once" must not depend on how soon React gets to re-render.
  const responding = useRef(new Set<string>());
  // Visits whose answer was accepted: the view may still show one as waiting for a moment.
  const [answered, setAnswered] = useState<ReadonlySet<string>>(() => new Set());

  // An answer the server refused because the run had moved on, or one still being typed when another ILD
  // took the item. It belongs to the work item, not to a run: the refusal usually comes with a newer run.
  const [movedOn, setMovedOn] = useState<Undelivered | null>(null);
  const dismissMovedOn = () => setMovedOn(null);

  const latestRunId = workItem?.latestLoopRunId ?? null;
  const takenBy = (workItem && holderElsewhere(workItem)?.name) ?? null;
  const typed = useLatest(reply);
  // The new status of an item can show before the claim that explains it, and clears the reply.
  const cleared = useRef("");
  useEffect(() => {
    const { input, loading } = typed.current;
    // One on its way is settled by its own outcome.
    if (input.trim() && !loading) cleared.current = input;
    if (takenBy && cleared.current) {
      setMovedOn({ text: cleared.current, claimedBy: takenBy });
      cleared.current = "";
    }
    setReply((r) => (r.forRun === latestRunId ? { ...r, input: "" } : idleReply(latestRunId)));
  }, [workItem?.id, workItem?.status, latestRunId, takenBy, typed]);

  // With `drafts` the replies are kept there instead, beyond this view's life.
  useSyncExternalStore(drafts?.subscribe ?? unchanging, drafts?.version ?? noVersion);

  const replyFor = (runId: string | null, runNodeId?: string): Reply => {
    if (drafts && runId) return { forRun: runId, ...drafts.read(runId) };
    const own = reply.forRun === runId ? reply : idleReply(runId);
    return runId && runNodeId && answered.has(visitKey(runId, runNodeId))
      ? { ...own, loading: true }
      : own;
  };

  /** Settles the question the run waits at now, whatever it waits at when called. */
  const updaterOf = (runId: string) => {
    const question = drafts?.questionOf(runId);
    return (change: Partial<Reply>) => {
      if (drafts && question) drafts.update(question, change);
      else setReply((r) => (r.forRun === runId ? { ...r, ...change } : r));
    };
  };

  const setReplyInput = (runId: string, input: string) => {
    cleared.current = "";
    updaterOf(runId)({ input });
  };

  /** Passes a refused note's failure on, having set the note aside when its box goes with the item. */
  const keepNote = (note: string | undefined) => (error: unknown) => {
    const { claimedBy } = (error ?? {}) as Partial<ApiError>;
    // With `drafts` the note is kept there, and reported once the run no longer waits.
    if (claimedBy && note?.trim() && !drafts) setMovedOn({ text: note, claimedBy });
    throw error;
  };

  // Not runAction: a refused answer is shown beside the buttons for a retry,
  // where runAction's failure would reach no further than the console. Its
  // outcome settles only the reply of the run it was sent to.
  const submitAnswer = async (
    runId: string,
    runNodeId: string | undefined,
    submit: (id: string, runId: string, input: string) => Promise<unknown>,
  ) => {
    const { input, loading } = replyFor(runId, runNodeId);
    // What one press holds: the run, or with `drafts` the question, which a run can follow with another.
    const held = drafts?.questionOf(runId) ?? runId;
    // With `drafts` an accepted answer is held by its question instead.
    const visit = !drafts && runNodeId ? visitKey(runId, runNodeId) : null;
    if (!workItem || loading || responding.current.has(held)) return;
    if (visit && responding.current.has(visit)) return;
    const update = updaterOf(runId);
    responding.current.add(held);
    update({ loading: true, error: null });
    // Set when the server has settled the answer (taken or refused) but the
    // view cannot vouch for the question any more: the controls stay held rather
    // than offering it again.
    let keepHeld = false;
    try {
      await whileBusy(async () => {
        try {
          await submit(workItem.id, runId, input);
        } catch (error) {
          const { status, code, claimedBy } = (error ?? {}) as Partial<ApiError>;
          // An open agent terminal refuses the answer too, but the question stays
          // open: the text is kept to be sent once the terminal is closed.
          if (status !== 409 || code === "agent-terminal-open") {
            update({
              error: (error as { message?: string })?.message ?? "Failed to submit the answer.",
            });
            return;
          }
          // Nothing was waiting for this answer. The text is set aside with a
          // notice rather than left in a box that may outlive the refusal, and
          // the controls stay held until the dialog shows where the run is now.
          const undelivered = { text: input, ...(claimedBy && { claimedBy }) };
          if (drafts) drafts.addMovedOn({ workItemId: workItem.id, ...undelivered });
          else setMovedOn(undelivered);
          update({ input: "" });
          if (!(await refreshView())) {
            keepHeld = true;
            update({
              error:
                "Your feedback was not sent, and this view could not be refreshed — reload the page to see where the run is now.",
            });
          }
          return;
        }
        // A view that is left and come back to must not offer what was sent.
        if (drafts) update({ input: "" });
        // The answer is in, and the run has moved on: the controls stay held
        // until the view is showing that, so a second press cannot answer a
        // question that has already been answered. If it cannot be read back,
        // this view is still showing the run as waiting, and the only honest
        // thing it can do is say so and stay held. With `drafts` a successful
        // read may still list the question, and replies are kept by question, so
        // an accepted one is never released.
        const refreshed = await refreshView();
        keepHeld = !refreshed || drafts !== undefined;
        if (refreshed && visit) {
          responding.current.add(visit);
          setAnswered((visits) => new Set(visits).add(visit));
          update({ input: "" });
        }
        if (!refreshed) {
          update({
            error:
              "Your answer was accepted, but this view could not be refreshed — reload the page to see where the run is now.",
          });
        }
      });
    } finally {
      if (!keepHeld) {
        responding.current.delete(held);
        update({ loading: false });
      }
    }
  };

  // `runNodeId` is the question on screen: the visit the run was read to wait at.
  const handleApprove = (runId: string, runNodeId?: string) =>
    submitAnswer(runId, runNodeId, (id, run, input) =>
      workItemService.humanFeedbackInput(id, run, input, runNodeId),
    );

  // Pass any typed feedback through to the OnFailure successor as {{Node.Input}}.
  const handleReject = (runId: string, runNodeId?: string) =>
    submitAnswer(runId, runNodeId, (id, run, input) =>
      workItemService.humanFeedbackReject(id, run, input || undefined, runNodeId),
    );

  // Route the parked node to one of its named outputs (a Human/PR button).
  const handleEdge = (runId: string, name: string, runNodeId?: string) =>
    submitAnswer(runId, runNodeId, (id, run, input) =>
      workItemService.humanFeedbackEdge(id, run, name, input, runNodeId),
    );

  return {
    replyFor,
    setReplyInput,
    movedOn,
    dismissMovedOn,
    keepNote,
    handleApprove,
    handleReject,
    handleEdge,
  };
}

export type RunAnswerAct = Omit<ReturnType<typeof useRunAnswer>, "keepNote">;
