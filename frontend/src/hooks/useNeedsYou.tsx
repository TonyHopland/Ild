import {
  createContext,
  useCallback,
  useContext,
  useEffect,
  useState,
  useSyncExternalStore,
  type ReactNode,
} from "react";
import { workItemService } from "../services/auth";
import { requestService } from "../services/requests";
import { onRequestDecided } from "../services/requestDecisions";
import { WorkItemStatus } from "../types";
import type { SignalREventName } from "../types/signalr";
import { NeedsYouStore, type NeedsYou, type NeedsYouRead } from "./needsYouStore";
import { useChangeRefused } from "./useChangeRefused";
import { useJoinThenRefresh } from "./useJoinThenRefresh";
import { useSharedWorkItemHub } from "./useWorkItemHub";

export { needsYouEntries, type NeedsYouEntry } from "../utils/needsYou";
export type { NeedsYou } from "./needsYouStore";

/** The board events that make what waits for a person worth reading again. */
const HINTS: SignalREventName[] = [
  "RequestCreated",
  "RequestDecided",
  "WorkItemStateChanged",
  "WorkItemPrStatusChanged",
];

/** The server's answer to what waits for a person: all of it for the page, or only what the number needs. */
async function readNeedsYou(full: boolean): Promise<NeedsYouRead> {
  if (full) {
    const [requests, parked] = await Promise.all([
      requestService.list({ state: "pending" }),
      workItemService.getEveryInStatus(WorkItemStatus.HumanFeedback),
    ]);
    return { form: "full", requests, parked };
  }
  const [requests, parked] = await Promise.all([
    requestService.listPendingBrief(),
    workItemService.getEveryInStatusBrief(WorkItemStatus.HumanFeedback),
  ]);
  return { form: "brief", requests, parked };
}

const NeedsYouContext = createContext<NeedsYouStore | null>(null);

/**
 * Reads what waits for a person once for the whole signed-in app, however many places show it, on every
 * (re)connect of the shared work-item hub and again when a request is made or decided or an item changes status.
 */
export function NeedsYouProvider({ children }: { children: ReactNode }) {
  const hub = useSharedWorkItemHub();
  const { on, off } = hub;
  const [store] = useState(() => new NeedsYouStore(readNeedsYou));
  const refreshNow = useCallback(() => store.refreshNow(), [store]);

  useJoinThenRefresh(hub, null, refreshNow);

  // Without the WorkItem Server the list could not be read either, and what is shown would go.
  useChangeRefused(({ claimedBy }) => {
    if (claimedBy) store.request();
  });

  useEffect(() => {
    const onHint = () => store.request();
    for (const hint of HINTS) on(hint, onHint);
    const stopListening = onRequestDecided((id) => store.decided(id));
    return () => {
      for (const hint of HINTS) off(hint, onHint);
      stopListening();
      store.dispose();
    };
  }, [on, off, store]);

  return <NeedsYouContext.Provider value={store}>{children}</NeedsYouContext.Provider>;
}

function useNeedsYouStore(): NeedsYouStore {
  const store = useContext(NeedsYouContext);
  if (!store) throw new Error("The Needs you hooks must be used within a NeedsYouProvider");
  return store;
}

/**
 * What waits for a person across the whole board, for the Needs you page: every pending request and every
 * parked item in full. Having the page open makes the shared read the full one.
 */
export function useNeedsYou(): NeedsYou {
  const store = useNeedsYouStore();
  useEffect(() => store.watchPage(), [store]);
  return useSyncExternalStore(store.subscribe, () => store.getSnapshot().entries);
}

/** Reads what waits for a person at once; resolves to false when it could not be read. */
export function useNeedsYouRefresh(): () => Promise<boolean> {
  const store = useNeedsYouStore();
  return useCallback(() => store.refreshNow(), [store]);
}

/** How many entries on the Needs you list wait for a person here: the one number the header and the tab bar show; none until read, or when it cannot be. */
export function useNeedsYouCount(): number | null {
  const store = useNeedsYouStore();
  return useSyncExternalStore(store.subscribe, () => store.getSnapshot().count);
}
