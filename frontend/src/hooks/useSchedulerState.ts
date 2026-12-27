import { useCallback, useEffect, useState } from "react";
import { SCHEDULER_PROBLEM, SchedulerSettingKeys, settingsService } from "../services/auth";
import type { TypedSignalRMessage } from "../types/signalr";
import { errorMessage } from "../utils/errorMessage";
import { useJoinThenRefresh } from "./useJoinThenRefresh";
import { useSharedWorkItemHub } from "./useWorkItemHub";

/**
 * Whether the scheduler is running, read from the server and kept live over the
 * work-item hub, and a way to change it. The header's chip and the Settings
 * switch both read this, so they always say the same thing: on means running.
 * It listens on the app's shared work-item hub.
 */
export function useSchedulerState() {
  // null until the server has said, so nothing claims a state it has not read.
  const [running, setRunning] = useState<boolean | null>(null);
  // Why nothing new starts whatever the switch says; null when it can, or that is not known.
  const [serverProblem, setServerProblem] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const connection = useSharedWorkItemHub();
  const { on, off } = connection;

  const load = useCallback(async () => {
    try {
      const setting = await settingsService.get(SchedulerSettingKeys.IsPaused);
      setRunning(setting.value !== "true");
    } catch {
      // Keep the last-known state if the read fails.
    }
  }, []);
  const loadProblem = useCallback(async () => {
    try {
      const settings = await settingsService.getAll();
      setServerProblem(settings.find(({ key }) => key === SCHEDULER_PROBLEM)?.value ?? null);
    } catch {
      // As above.
    }
  }, []);
  const refresh = useCallback(() => {
    void load();
    void loadProblem();
  }, [load, loadProblem]);

  // Read once at once, so the state shows even while the hub is still connecting.
  useEffect(() => refresh(), [refresh]);
  // SchedulerStateChanged goes to the board's group only: join it on every
  // (re)connect, then read again, since a change made while out arrives by
  // neither path.
  useJoinThenRefresh(connection, null, refresh);

  useEffect(() => {
    const onChanged = (message: TypedSignalRMessage<"SchedulerStateChanged">) => {
      setRunning(!message.payload.isPaused);
      setServerProblem(message.payload.serverProblem ?? null);
    };
    on("SchedulerStateChanged", onChanged);
    return () => off("SchedulerStateChanged", onChanged);
  }, [on, off]);

  const set = useCallback(async (next: boolean) => {
    setBusy(true);
    setError(null);
    try {
      await settingsService.put(SchedulerSettingKeys.IsPaused, next ? "false" : "true");
      setRunning(next);
    } catch (err) {
      setError(errorMessage(err, "Failed to update the scheduler."));
    } finally {
      setBusy(false);
    }
  }, []);

  const clearError = useCallback(() => setError(null), []);
  return { running, serverProblem, busy, error, set, clearError };
}
