import { useState, useEffect, useRef } from "react";
import type { WorkItem } from "../../types";
import { workItemService } from "../../services/auth";
import type { AnswerDrafts } from "./answerDrafts";

/** A person's answer to one run: what they typed, whether it is on its way, and why it was refused. */
export interface Reply {
  forRun: string | null;
  input: string;
  loading: boolean;
  error: string | null;
}

const idleReply = (forRun: string | null): Reply => ({
  forRun,
  input: "",
  loading: false,
  error: null,
});

/** A person's answer to the run a work item is parked on. Each answer is sent once and settles only the run it was sent to. */
export function useRunAnswer(
  workItem: WorkItem | null,
  whileBusy: <T>(act: () => Promise<T>) => Promise<T>,
  refetchWorkItem: () => Promise<boolean>,
  drafts?: AnswerDrafts,
) {
  // A reply belongs to the run it answers: its draft, wait and error are kept
  // with that run's id and shown for no other. A new latest run starts afresh.
  const [reply, setReply] = useState<Reply>(() => idleReply(workItem?.latestLoopRunId ?? null));
  // The answer buttons render disabled while one is in flight, but only once
  // this render has happened. The guard is a ref because "each answer is sent
  // once" must not depend on how soon React gets to re-render.
  const responding = useRef(new Set<string>());

  const latestRunId = workItem?.latestLoopRunId ?? null;
  useEffect(() => {
    setReply((r) => (r.forRun === latestRunId ? { ...r, input: "" } : idleReply(latestRunId)));
  }, [workItem?.id, workItem?.status, latestRunId]);

  const replyFor = (runId: string | null): Reply => {
    const own = reply.forRun === runId ? reply : idleReply(runId);
    return drafts && runId ? { ...own, input: drafts.read(runId) } : own;
  };

  const updateReply = (runId: string, change: Partial<Reply>) =>
    setReply((r) => (r.forRun === runId ? { ...r, ...change } : r));

  const setReplyInput = (runId: string, input: string) => {
    drafts?.write(runId, input);
    updateReply(runId, { input });
  };

  // An answer the server refused because the run had moved on. It belongs to
  // the work item, not to a run: the refusal usually comes with a newer run.
  const [movedOn, setMovedOn] = useState<{ text: string } | null>(null);
  const dismissMovedOn = () => setMovedOn(null);

  // Not runAction: a refused answer is shown beside the buttons for a retry,
  // where runAction's failure would reach no further than the console. Its
  // outcome settles only the reply of the run it was sent to.
  const submitAnswer = async (
    runId: string,
    submit: (id: string, runId: string, input: string) => Promise<unknown>,
  ) => {
    if (!workItem || responding.current.has(runId)) return;
    const { input } = replyFor(runId);
    const dropDraft = drafts?.dropper(runId);
    responding.current.add(runId);
    updateReply(runId, { loading: true, error: null });
    // Set when the server has settled the answer (taken or refused) but the
    // dialog could not be brought up to date: the controls stay held rather than
    // offering again a question this view can no longer vouch for.
    let heldUntilReload = false;
    try {
      await whileBusy(async () => {
        try {
          await submit(workItem.id, runId, input);
        } catch (error) {
          if ((error as { status?: number })?.status !== 409) {
            updateReply(runId, {
              error: (error as { message?: string })?.message ?? "Failed to submit the answer.",
            });
            return;
          }
          // Nothing was waiting for this answer. The text is set aside with a
          // notice rather than left in a box that may outlive the refusal, and
          // the controls stay held until the dialog shows where the run is now.
          setMovedOn({ text: input });
          dropDraft?.();
          updateReply(runId, { input: "" });
          if (!(await refetchWorkItem())) {
            heldUntilReload = true;
            updateReply(runId, {
              error:
                "Your feedback was not sent, and this view could not be refreshed — reload the page to see where the run is now.",
            });
          }
          return;
        }
        dropDraft?.();
        // The answer is in, and the run has moved on: the controls stay held
        // until the dialog is showing that, so a second press cannot answer a
        // question that has already been answered. If the item cannot be read
        // back, this view is still showing the run as waiting, and the only
        // honest thing it can do is say so and stay held.
        if (!(await refetchWorkItem())) {
          heldUntilReload = true;
          updateReply(runId, {
            error:
              "Your answer was accepted, but this view could not be refreshed — reload the page to see where the run is now.",
          });
        }
      });
    } finally {
      if (!heldUntilReload) {
        responding.current.delete(runId);
        updateReply(runId, { loading: false });
      }
    }
  };

  const handleApprove = (runId: string) =>
    submitAnswer(runId, (id, run, input) => workItemService.humanFeedbackInput(id, run, input));

  // Pass any typed feedback through to the OnFailure successor as {{Node.Input}}.
  const handleReject = (runId: string) =>
    submitAnswer(runId, (id, run, input) =>
      workItemService.humanFeedbackReject(id, run, input || undefined),
    );

  // Route the parked node to one of its named outputs (a Human/PR button).
  const handleEdge = (runId: string, name: string) =>
    submitAnswer(runId, (id, run, input) =>
      workItemService.humanFeedbackEdge(id, run, name, input),
    );

  return {
    replyFor,
    setReplyInput,
    movedOn,
    dismissMovedOn,
    handleApprove,
    handleReject,
    handleEdge,
  };
}

export type RunAnswerAct = ReturnType<typeof useRunAnswer>;
