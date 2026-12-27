import { createContext, useContext, useState, useEffect } from "react";
import { loopRunService } from "../services/auth";
import { WorkItemStatus, type WorkItem } from "../types";
import { FEEDBACK_REASON } from "../utils/labels";

/** Prompts already read or being read, by run, event type and the state of the item; a page that lists many runs shares one. */
export type RenderedPromptCache = Map<string, Promise<string | null>>;

export const RenderedPromptCacheContext = createContext<RenderedPromptCache | null>(null);

async function readPrompt(runId: string, eventType: string): Promise<string | null> {
  const page = await loopRunService.getEvents(runId, 0, 500);
  const rendered = [...(page.entries || [])].reverse().find((e) => e.eventType === eventType);
  return rendered?.payload ?? null;
}

/**
 * Fetches the rendered prompt for a suspended node by walking the event log
 * backwards for a specific event type. Returns null when the run id is
 * missing, the event is not found, or an error occurs. Within a
 * {@link RenderedPromptCacheContext}, a prompt is read once per `version` of the item.
 */
export default function useRenderedPrompt(
  runId: string | undefined,
  eventType: string,
  version = "",
): string | null {
  const [prompt, setPrompt] = useState<string | null>(null);
  const cache = useContext(RenderedPromptCacheContext);

  useEffect(() => {
    if (!runId) {
      setPrompt(null);
      return;
    }
    let cancelled = false;
    const key = `${runId}|${eventType}|${version}`;
    let read = cache?.get(key);
    if (!read) {
      read = readPrompt(runId, eventType);
      cache?.set(key, read);
      read.catch(() => {
        if (cache && cache.get(key) === read) cache.delete(key);
      });
    }
    read.then(
      (text) => {
        if (!cancelled) setPrompt(text);
      },
      () => {
        if (!cancelled) setPrompt(null);
      },
    );
    return () => {
      cancelled = true;
    };
  }, [runId, eventType, version, cache]);

  return prompt;
}

/**
 * The rendered prompt of the node a work item is parked on, when that is a Human
 * node waiting for input or a PR node waiting for a merge; null for any other wait.
 */
export function useFeedbackPrompt(workItem: WorkItem | null): string | null {
  const runId = workItem?.currentLoopRunId ?? undefined;
  const parked = workItem?.status === WorkItemStatus.HumanFeedback;
  const reason = workItem?.humanFeedbackReason;
  const version = workItem?.statusReasonAt ?? workItem?.updatedAt ?? "";
  const humanPrompt = useRenderedPrompt(
    parked && reason === FEEDBACK_REASON.HumanInputNeeded ? runId : undefined,
    "NodeStarted",
    version,
  );
  const prPrompt = useRenderedPrompt(
    parked && reason === FEEDBACK_REASON.PrAwaitingMerge ? runId : undefined,
    "NodeStarted",
    version,
  );
  return reason === FEEDBACK_REASON.PrAwaitingMerge ? prPrompt : humanPrompt;
}
