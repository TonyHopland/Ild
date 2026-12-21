import { useState, useEffect } from "react";
import { loopRunService } from "../services/auth";
import { WorkItemStatus, type WorkItem } from "../types";

/**
 * Fetches the rendered prompt for a suspended node by walking the event log
 * backwards for a specific event type. Returns null when the run id is
 * missing, the event is not found, or an error occurs.
 */
export default function useRenderedPrompt(
  runId: string | undefined,
  eventType: string,
): string | null {
  const [prompt, setPrompt] = useState<string | null>(null);

  useEffect(() => {
    if (!runId) {
      setPrompt(null);
      return;
    }
    let cancelled = false;
    void (async () => {
      try {
        const page = await loopRunService.getEvents(runId, 0, 500);
        if (cancelled) return;
        const rendered = [...(page.entries || [])].reverse().find((e) => e.eventType === eventType);
        setPrompt(rendered?.payload ?? null);
      } catch {
        if (!cancelled) setPrompt(null);
      }
    })();
    return () => {
      cancelled = true;
    };
  }, [runId, eventType]);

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
  const humanPrompt = useRenderedPrompt(
    parked && reason === "Human Input Needed" ? runId : undefined,
    "NodeStarted",
  );
  const prPrompt = useRenderedPrompt(
    parked && reason === "PR Awaiting Merge" ? runId : undefined,
    "NodeStarted",
  );
  return reason === "PR Awaiting Merge" ? prPrompt : humanPrompt;
}
