import { useEffect } from "react";
import { feedbackReasonLabel } from "../utils/labels";
import { parksItem, requestKindLabel } from "../utils/requests";
import { PreferenceKeys, getPreference } from "../utils/userPreferences";
import { useSharedWorkItemHub } from "./useWorkItemHub";
import type { TypedSignalRMessage } from "../types/signalr";

/** How long a parked item waits for the request that parked it to be heard before it is announced itself. */
const SETTLE_MS = 1000;
/** How recent a parking request has to be to be what an item's feedback hint is about. */
const SAME_EVENT_MS = 5000;

/** Shows a browser notification when the user has them on and the browser allows them. */
function notify(body: string) {
  const enabled = getPreference(PreferenceKeys.NotificationsEnabled) !== "false";
  if (enabled && typeof Notification !== "undefined" && Notification.permission === "granted")
    new Notification("Needs you", { body });
}

/**
 * Tells the user, wherever the app is open, when something new waits for them: a request made
 * (in the UI's wording for what it asks) or a run parked for a person. An item parked by a request
 * that parks it is told once, as that request. On the app's shared work-item hub.
 */
export function useRequestNotifications() {
  const { on, off } = useSharedWorkItemHub();

  useEffect(() => {
    const parkedAt = new Map<string, number>();
    const timers = new Set<ReturnType<typeof setTimeout>>();

    const onRequestCreated = (message: TypedSignalRMessage<"RequestCreated">) => {
      const { kind, workItemId } = message.payload;
      if (workItemId && parksItem(message.payload)) parkedAt.set(workItemId, Date.now());
      notify(workItemId ? `${requestKindLabel(kind)} on #${workItemId}` : requestKindLabel(kind));
    };

    const onHumanFeedback = (message: TypedSignalRMessage<"HumanFeedbackRequired">) => {
      const { workItemId, reason } = message.payload;
      const timer = setTimeout(() => {
        timers.delete(timer);
        const requested = parkedAt.get(workItemId);
        if (requested !== undefined && Date.now() - requested < SAME_EVENT_MS + SETTLE_MS) return;
        notify(`#${workItemId}: ${feedbackReasonLabel(reason)}`);
      }, SETTLE_MS);
      timers.add(timer);
    };

    on("RequestCreated", onRequestCreated);
    on("HumanFeedbackRequired", onHumanFeedback);
    return () => {
      off("RequestCreated", onRequestCreated);
      off("HumanFeedbackRequired", onHumanFeedback);
      timers.forEach(clearTimeout);
    };
  }, [on, off]);
}
