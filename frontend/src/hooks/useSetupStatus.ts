import { useCallback, useEffect, useState } from "react";
import { setupService, type SetupStatus } from "../services/auth";

const CHANGED_EVENT = "ild:setup-changed";
// While nothing can run yet the setup is likely changing on another page, so it is read again now and then.
const POLL_MS = 15000;

/** Tells every `useSetupStatus` on the page to read the status again. */
export function notifySetupChanged() {
  window.dispatchEvent(new Event(CHANGED_EVENT));
}

/**
 * Which first-run setup steps the instance has done, read from the server on mount, when the window gets focus,
 * after `notifySetupChanged`, and every so often while nothing can run yet. null until the server has said.
 */
export function useSetupStatus() {
  const [status, setStatus] = useState<SetupStatus | null>(null);

  const refresh = useCallback(async () => {
    try {
      setStatus(await setupService.get());
    } catch {
      // Keep the last-known status if the read fails.
    }
  }, []);

  useEffect(() => {
    const read = () => void refresh();
    read();
    window.addEventListener("focus", read);
    window.addEventListener(CHANGED_EVENT, read);
    return () => {
      window.removeEventListener("focus", read);
      window.removeEventListener(CHANGED_EVENT, read);
    };
  }, [refresh]);

  const waiting = status !== null && !status.canRun;
  useEffect(() => {
    if (!waiting) return;
    const timer = setInterval(() => void refresh(), POLL_MS);
    return () => clearInterval(timer);
  }, [waiting, refresh]);

  return { status, refresh };
}
