import { useCallback, useRef, useState } from "react";
import { chatService } from "../services/auth";
import type { ChatSession } from "../types";

// Stands in for the turn a message has just started, between posting it and the
// server naming that turn. A message interrupts rather than queues, so whatever
// turn id we were holding is already stale — and the chat is busy either way.
export const PENDING_TURN = "pending";

/** The turn in flight for the open chat: its streamed text, and the claims of a send or a stop on it. */
export function useChatTurn() {
  const [streaming, setStreaming] = useState("");
  const [retry, setRetry] = useState<{ attempt: number; maxAttempts: number } | null>(null);
  // Which turn wrote what is in the streamed buffer, so a delta from another turn
  // replaces it instead of appending to it.
  const streamingTurnRef = useRef<string | null>(null);
  // The turn the server has in flight for the open chat, or null when it is idle:
  // the one thing the working indicator and the stop button are drawn from. The
  // server owns this — inferring it from message events is what lost the stop
  // button the moment one turn handed over to the next.
  const [turn, setTurn] = useState<string | null>(null);
  const turnRef = useRef<string | null>(null);
  // Turns the open chat's view saw another turn's start replace. A replaced turn
  // is over, so no read may make it the chat's turn again — a read taken during
  // the hand-over can still name it, and completing it would then end the chat
  // under the turn that replaced it. Belongs to the chat open now: cleared
  // whenever the view moves to another chat or none.
  const replacedTurnsRef = useRef(new Set<string>());
  // Bumped by every turn change a read must not overrule — a hub event, a send,
  // leaving or opening a chat — so a snapshot taken before one of those can tell
  // that what it was asked about has moved on. Monotonic on purpose: a turn value
  // that left and came back is still a later epoch. A read applying its own
  // answer deliberately does not move it; reads are ordered against each other
  // in useChatSession, and moving the epoch here would let one read silence a newer one.
  const epochRef = useRef(0);
  // The send currently in flight and the chat it was sent to, or null when there is
  // none. Until it comes back the server may not have registered its turn yet, so
  // for that chat every other snapshot is answering about a chat it cannot know is
  // busy: only the send's own read, taken once the request has returned, may settle
  // what it put up. It says nothing about any other chat, which goes on reading its
  // own state as usual.
  const sendRef = useRef(0);
  const pendingSendRef = useRef<{ chatSessionId: string; send: number } | null>(null);
  // The stop request in flight and the chat it was sent to, or null when there is
  // none. Held by chat rather than as a bare flag because the view is one
  // component for every chat: a stop pressed in one of them must not disable the
  // button in another the user opens while it is still going. Numbered like the
  // send above, and for the same reason — the chat id alone does not say which stop
  // this is, so a stop coming back late would release a newer stop's claim and
  // re-enable the button underneath it, with that one still in flight.
  const stopRef = useRef(0);
  const [stoppingChat, setStoppingChat] = useState<{ chatSessionId: string; stop: number } | null>(
    null,
  );
  const isStopping = (chatSessionId: string | undefined) =>
    stoppingChat !== null && stoppingChat.chatSessionId === chatSessionId;

  // Both claims above are held only while a request of this view's is still out,
  // and each is released by the request that made it — but a request that never
  // comes back never releases anything, and a claim belongs to the view that made
  // it rather than to the chat or to the process. So leaving a chat drops them.
  // Otherwise the next visit to that chat would discard the very read that settles
  // its controls, leaving a stop button and a working indicator that nothing can
  // clear, and would keep that button disabled for a stop nobody is waiting for.
  // Nothing needs releasing on unmount: these die with the component, and closing
  // the panel does not unmount it or leave the chat.
  const releaseRequestClaims = useCallback(() => {
    pendingSendRef.current = null;
    setStoppingChat(null);
  }, []);
  const busy = turn !== null;

  // Whether an event belongs to the turn whose text is on screen.
  //
  // The placeholder matches anything, and lives only from the click until the send
  // request answers with the turn it started. That is deliberate rather than
  // approximate: within that window the server has not registered the message yet,
  // so the turn being displaced is still running and still the turn on screen — its
  // deltas are the text the user is reading, and rejecting them would tear a hole
  // in it, including on a send that never arrives, where that turn simply carries
  // on. What it streamed in the window is dropped wholesale when the turn value
  // moves on, because a start or an answer naming a different turn clears the
  // buffer, so its text is never grown on top of.
  //
  // Once the send has answered there is no placeholder to abuse: from then on this
  // chat's turn is known by id, whether or not the start broadcast ever arrived.
  const isCurrentTurn = useCallback(
    (turnId: string) => turnRef.current === PENDING_TURN || turnRef.current === turnId,
    [],
  );

  // The only writer of the turn value, so the ref the once-registered hub
  // handlers read never drifts from the state the view renders.
  const setTurnValue = useCallback((next: string | null) => {
    turnRef.current = next;
    setTurn(next);
  }, []);

  // Every turn change except a state read applying its own answer: those are the
  // changes a snapshot already in flight must not be allowed to undo.
  const applyTurn = useCallback(
    (next: string | null) => {
      epochRef.current += 1;
      setTurnValue(next);
    },
    [setTurnValue],
  );

  // The streamed text belongs to the turn that wrote it. A delta from a different
  // turn starts the buffer over rather than adding to it, so two turns' replies can
  // never run together on screen — not while the placeholder is up, and not if a
  // start broadcast goes missing. Deltas append only within one turn.
  const streamDelta = useCallback((turnId: string, delta: string) => {
    const carryOn = streamingTurnRef.current === turnId;
    streamingTurnRef.current = turnId;
    setRetry(null);
    setStreaming((prev) => (carryOn ? prev + delta : delta));
  }, []);

  /** Nothing should be streaming at all: a turn ended, or the view left the chat. */
  const clearStream = useCallback(() => {
    streamingTurnRef.current = null;
    setStreaming("");
    setRetry(null);
  }, []);

  // Drops a partial written by any turn other than this one, and keeps one written
  // by this turn: learning the name of the turn already streaming must not throw
  // away the text it has streamed so far.
  const clearStreamUnlessFrom = useCallback(
    (turnId: string | null) => {
      if (streamingTurnRef.current !== null && streamingTurnRef.current !== turnId) clearStream();
    },
    [clearStream],
  );

  // Cancel the in-flight turn. The turn value is deliberately left alone: the
  // server persists the partial reply and announces it over the hub, so the turn
  // ends through the same ChatTurnCompleted the client waits for when one
  // finishes on its own. The turn can also finish between render and click, which
  // makes the call a no-op (or a 404 on a chat already gone) — nothing to report,
  // so it is swallowed.
  const stop = async (
    session: ChatSession | null,
    refreshActiveState: (id: string) => Promise<void>,
  ) => {
    if (!session || isStopping(session.id)) return;
    const id = session.id;
    const myStop = ++stopRef.current;
    setStoppingChat({ chatSessionId: id, stop: myStop });
    let accepted = false;
    try {
      await chatService.interrupt(id);
      accepted = true;
    } catch {
      /* nothing left to cancel */
    } finally {
      // Released only by the stop that claimed it, so a stop that comes back late —
      // after the user left the chat and pressed stop again in it — leaves the claim
      // of the one still in flight alone, rather than re-enabling its button.
      setStoppingChat((current) => (current?.stop === myStop ? null : current));
    }

    // Only a stop the server accepted tells us anything: by then it may have
    // ended the turn without its completion ever reaching us. A rejected one
    // changes nothing, and must leave the button live for another attempt.
    if (accepted) await refreshActiveState(id).catch((err) => console.error(err));
  };

  return {
    streaming,
    retry,
    setRetry,
    streamingTurnRef,
    turnRef,
    replacedTurnsRef,
    epochRef,
    sendRef,
    pendingSendRef,
    busy,
    releaseRequestClaims,
    isCurrentTurn,
    setTurnValue,
    applyTurn,
    streamDelta,
    clearStream,
    clearStreamUnlessFrom,
    isStopping,
    stop,
  };
}
