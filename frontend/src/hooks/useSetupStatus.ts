import { useCallback, useSyncExternalStore } from "react";
import { setupService, type SetupStatus } from "../services/auth";

const CHANGED_EVENT = "ild:setup-changed";
// While the checklist shows, the setup is likely changing on another page, so it is read again now and then.
const POLL_MS = 15000;

// One status for the whole page: the header chip and the taskboard read the same value, from one request.
let current: SetupStatus | null = null;
let readers = 0;
let inFlight: Promise<void> | null = null;
let pollTimer: ReturnType<typeof setInterval> | null = null;
const listeners = new Set<() => void>();

function publish(next: SetupStatus | null) {
  current = next;
  listeners.forEach((l) => l());
}

function read(): Promise<void> {
  inFlight ??= setupService
    .get()
    .then(publish)
    .catch(() => {
      // Keep the last-known status if the read fails.
    })
    .finally(() => {
      inFlight = null;
    });
  return inFlight;
}

const readNow = () => void read();

/** A read that starts after any read already out, which may have been answered before a change just made. */
const readAfterChange = () => void (inFlight ?? Promise.resolve()).then(() => read());

function syncPoll() {
  const wanted = readers > 0 && current?.showChecklist === true;
  if (wanted && pollTimer === null) pollTimer = setInterval(readNow, POLL_MS);
  if (!wanted && pollTimer !== null) {
    clearInterval(pollTimer);
    pollTimer = null;
  }
}

function subscribe(listener: () => void) {
  listeners.add(listener);
  listeners.add(syncPoll);
  if (readers++ === 0) {
    window.addEventListener("focus", readNow);
    window.addEventListener(CHANGED_EVENT, readAfterChange);
    readNow();
  }
  return () => {
    listeners.delete(listener);
    if (--readers === 0) {
      listeners.delete(syncPoll);
      window.removeEventListener("focus", readNow);
      window.removeEventListener(CHANGED_EVENT, readAfterChange);
      if (pollTimer !== null) clearInterval(pollTimer);
      pollTimer = null;
      current = null;
    }
  };
}

/** Tells every `useSetupStatus` on the page to read the status again. */
export function notifySetupChanged() {
  window.dispatchEvent(new Event(CHANGED_EVENT));
}

/**
 * Which first-run setup steps the instance has done, null until the server has said. All users of the hook share one
 * status and one request: it is read on mount, when the window gets focus, after `notifySetupChanged`, and every so
 * often while the checklist shows.
 */
export function useSetupStatus() {
  const status = useSyncExternalStore(
    subscribe,
    () => current,
    () => null,
  );
  const refresh = useCallback(() => (inFlight ?? Promise.resolve()).then(() => read()), []);
  return { status, refresh };
}
