import { useEffect, useState } from "react";

/**
 * The current time in milliseconds, refreshed every `intervalMs`, so a duration shown from it
 * counts up. With `null` it does not tick: it holds the time it last read.
 */
export function useNow(intervalMs: number | null): number {
  const [now, setNow] = useState(Date.now);
  useEffect(() => {
    if (intervalMs === null) return;
    const id = setInterval(() => setNow(Date.now()), intervalMs);
    return () => clearInterval(id);
  }, [intervalMs]);
  return now;
}
