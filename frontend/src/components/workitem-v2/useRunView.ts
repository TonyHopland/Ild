import { useCallback, useEffect, useRef, useState } from "react";
import type { LoopRun, RunConversationMessage } from "../../types";
import type { TypedSignalRMessage } from "../../types/signalr";
import { loopRunService } from "../../services/auth";
import { sameData } from "../../utils/sameData";
import { useSignalR } from "../../hooks/useSignalR";

export interface RunView {
  /** The run's detail as last read; null until a read has landed. */
  run: LoopRun | null;
  /** The run's conversation so far, in event order, each message once. */
  messages: RunConversationMessage[];
  /** Why the last conversation read failed; null once one succeeds. */
  error: string | null;
  /** Whether a conversation read has answered, or there is no run to read. */
  conversationRead: boolean;
  /** The newest request to run checks the hub has announced, 0 before any: a cue to read the checks again. */
  checksRequested: number;
  /** How often the run hub was joined again after the first time; what it announced meanwhile is lost. */
  reconnections: number;
}

function merge(
  known: RunConversationMessage[],
  read: RunConversationMessage[],
): RunConversationMessage[] {
  if (read.length === 0) return known;
  const byId = new Map(known.map((m) => [m.id, m]));
  let changed = false;
  for (const m of read) {
    const have = byId.get(m.id);
    if (have && sameData(have, m)) continue;
    byId.set(m.id, m);
    changed = true;
  }
  // A read that added or changed nothing keeps the list as it was, so nothing
  // downstream re-renders.
  if (!changed) return known;
  return [...byId.values()].sort((a, b) => a.id - b.id);
}

/**
 * One run as the Action tab shows it: its detail and its conversation, kept
 * current over the run hub in whatever state the run is. Owned by a component
 * keyed by `runId`, so everything here belongs to that one run and goes with
 * it. The detail is read again when `actionsSettled`, the count of actions on
 * the run that went through, moves.
 *
 * While the run is the item's current run, its detail is `current.run`, which
 * the item's view already keeps fresh, and is not read a second time here.
 */
export function useRunView(
  runId: string | null,
  actionsSettled: number,
  current: { isCurrent: boolean; run: LoopRun | null },
): RunView {
  const [run, setRun] = useState<LoopRun | null>(null);
  const ownRead = !current.isCurrent;
  const shared = current.isCurrent && current.run?.id === runId ? current.run : null;
  const [messages, setMessages] = useState<RunConversationMessage[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [conversationRead, setConversationRead] = useState(!runId);
  const [checksRequested, setChecksRequested] = useState(0);
  const [joins, setJoins] = useState(0);
  const mounted = useRef(true);
  // The newest event a conversation read has covered; reads go on from it.
  const cursor = useRef(0);
  const reading = useRef(false);
  const readAgain = useRef(false);
  const readingRun = useRef(false);
  const readRunAgain = useRef(false);
  const { on, off, invoke, connectionState } = useSignalR("/hubs/loop-run");

  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
    };
  }, []);

  // One read at a time: asking during a read reads once more after it, from
  // wherever that read left the cursor.
  const readConversation = useCallback(
    function read() {
      if (!runId) return;
      if (reading.current) {
        readAgain.current = true;
        return;
      }
      reading.current = true;
      loopRunService
        .getConversation(runId, cursor.current)
        .then(
          (page) => {
            if (!mounted.current) return;
            cursor.current = Math.max(cursor.current, page.lastEventId ?? 0);
            setMessages((known) => merge(known, page.messages));
            setError(null);
          },
          (e: unknown) => {
            if (!mounted.current) return;
            setError(
              (e as { message?: string })?.message ?? "The conversation could not be loaded.",
            );
          },
        )
        .finally(() => {
          reading.current = false;
          if (mounted.current) setConversationRead(true);
          if (mounted.current && readAgain.current) {
            readAgain.current = false;
            read();
          }
        });
    },
    [runId],
  );

  // Like the conversation, one read at a time, so a burst of events costs at
  // most one more; a failed read leaves the last detail in place.
  const readRun = useCallback(
    function read() {
      if (!runId || !ownRead) return;
      if (readingRun.current) {
        readRunAgain.current = true;
        return;
      }
      readingRun.current = true;
      loopRunService
        .getById(runId)
        .then(
          (r) => {
            if (mounted.current) setRun((had) => (sameData(had, r) ? had : r));
          },
          () => {},
        )
        .finally(() => {
          readingRun.current = false;
          if (mounted.current && readRunAgain.current) {
            readRunAgain.current = false;
            read();
          }
        });
    },
    [runId, ownRead],
  );

  // A run that stops being the current one keeps showing its last detail until
  // its own read lands.
  useEffect(() => {
    if (shared) setRun((had) => (sameData(had, shared) ? had : shared));
  }, [shared]);

  useEffect(() => {
    readConversation();
  }, [readConversation]);

  useEffect(() => {
    readRun();
  }, [readRun, actionsSettled]);

  // Events are hints: anything missed while disconnected is read again once
  // the connection is back and the run's group joined.
  useEffect(() => {
    if (!runId || connectionState !== "connected") return;
    let attached = true;
    const onEventLogged = (message: TypedSignalRMessage<"EventLogged">) => {
      if (message.payload.runId === runId && message.payload.eventType === "ChecksRequested")
        setChecksRequested((had) => Math.max(had, message.payload.id));
      if (message.payload.runId === runId && message.payload.id > cursor.current)
        readConversation();
    };
    const onRunChanged = (
      message: TypedSignalRMessage<"LoopRunStateChanged" | "NodeStateChanged" | "RunHalted">,
    ) => {
      if (message.payload.runId === runId) readRun();
    };
    on("EventLogged", onEventLogged);
    on("LoopRunStateChanged", onRunChanged);
    on("NodeStateChanged", onRunChanged);
    on("RunHalted", onRunChanged);
    void Promise.resolve(invoke("SubscribeToRun", runId))
      .catch(() => {})
      .then(() => {
        if (!attached) return;
        setJoins((n) => n + 1);
        readConversation();
        readRun();
      });
    return () => {
      attached = false;
      off("EventLogged", onEventLogged);
      off("LoopRunStateChanged", onRunChanged);
      off("NodeStateChanged", onRunChanged);
      off("RunHalted", onRunChanged);
    };
  }, [runId, connectionState, on, off, invoke, readConversation, readRun]);

  return {
    run: ownRead ? run : shared,
    messages,
    error,
    conversationRead,
    checksRequested,
    reconnections: Math.max(0, joins - 1),
  };
}
