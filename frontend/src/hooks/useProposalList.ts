import { useCallback, useEffect, useRef, useState } from "react";
import { useJoinThenRefresh } from "./useJoinThenRefresh";
import { useLatest } from "./useLatest";
import type { SignalRConnection } from "./useSignalR";
import { useSharedWorkItemHub } from "./useWorkItemHub";
import type { SignalREventName, TypedSignalRMessage } from "../types/signalr";

/**
 * Where a target's requests are hinted to have changed: to the board on the
 * work-item hub. `listen` calls `changed` on each hint about the target, and
 * returns how to stop.
 */
export interface ProposalHint {
  listen: (hub: Pick<SignalRConnection, "on" | "off">, changed: () => void) => () => void;
}

/** A hint sent to the board on the work-item hub. */
export function boardHint<E extends SignalREventName>(
  event: E,
  matches: (payload: TypedSignalRMessage<E>["payload"]) => boolean = () => true,
): ProposalHint {
  return {
    listen: (hub, changed) => {
      const onHint = (msg: TypedSignalRMessage<E>) => {
        if (matches(msg.payload)) changed();
      };
      hub.on(event, onHint);
      return () => hub.off(event, onHint);
    },
  };
}

/** One hint that fires on any of `hints`. */
export function anyOf(hints: ProposalHint[]): ProposalHint {
  return {
    listen: (hub, changed) => {
      const stops = hints.map((hint) => hint.listen(hub, changed));
      return () => stops.forEach((stop) => stop());
    },
  };
}

/**
 * One kind of proposal as its list is read: a target is a mode and an id.
 * `key` names the kind: a list keeps its subscription and read while the key
 * stays the same, however often the descriptor itself is rebuilt.
 */
export interface ProposalListKind<M extends string, T> {
  key: string;
  read: (mode: M, id: string) => Promise<T[]>;
  hint: (mode: M, id: string) => ProposalHint;
}

interface ProposalsView<T> {
  targetKey: string;
  proposals: T[];
}

/** The target a list reads for, while it is still the list's target. */
interface Target {
  key: string;
  live: boolean;
}

/**
 * The proposals of one kind for one target, kept current by snapshot reads: on
 * every (re)connect once the hub group is joined, on a hint for this target, and
 * on `refresh`. Only the latest read for the current target is shown. Hints are
 * heard on the app's shared work-item hub.
 */
export function useProposalList<M extends string, T>(
  kind: ProposalListKind<M, T>,
  mode: M,
  id: string,
) {
  const targetKey = `${kind.key}:${mode}:${id}`;
  const kindRef = useLatest(kind);
  const connection = useSharedWorkItemHub();
  const { on, off } = connection;

  const [view, setView] = useState<ProposalsView<T> | null>(null);
  const generationRef = useRef(0);
  const targetRef = useRef<Target | null>(null);

  useEffect(() => {
    const target = { key: targetKey, live: true };
    targetRef.current = target;
    return () => {
      target.live = false;
    };
  }, [targetKey]);

  const refresh = useCallback(() => {
    const target = targetRef.current;
    if (target === null || target.key !== targetKey || !target.live) return;
    const generation = ++generationRef.current;
    const { read } = kindRef.current;
    void (async () => {
      try {
        const proposals = await read(mode, id);
        if (generation !== generationRef.current || !target.live) return;
        setView({ targetKey, proposals });
      } catch (err) {
        console.error(err);
      }
    })();
  }, [kindRef, targetKey, mode, id]);

  useJoinThenRefresh(connection, null, refresh);

  useEffect(
    () => kindRef.current.hint(mode, id).listen({ on, off }, refresh),
    [kindRef, on, off, mode, id, refresh],
  );

  const proposals = view?.targetKey === targetKey ? view.proposals : undefined;
  return { proposals, refresh };
}
