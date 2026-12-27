import { useEffect } from "react";
import { CHANGE_REFUSED_EVENT, type ChangeRefused } from "../services/api";
import { useLatest } from "./useLatest";

/** Calls `onRefused` whenever a change was refused over a claim or for want of the WorkItem Server. */
export function useChangeRefused(onRefused: (refusal: ChangeRefused) => void) {
  const latest = useLatest(onRefused);
  useEffect(() => {
    const listen = (e: Event) => latest.current((e as CustomEvent<ChangeRefused>).detail);
    window.addEventListener(CHANGE_REFUSED_EVENT, listen);
    return () => window.removeEventListener(CHANGE_REFUSED_EVENT, listen);
  }, [latest]);
}
