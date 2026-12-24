import { useCallback, useEffect, useRef, useState } from "react";
import { useSignalR } from "../hooks/useSignalR";
import { chatService } from "../services/auth";
import { setCurrentChatSessionId } from "../services/chatSessionStore";
import { endedChatSettingsWrites } from "../services/chatSettingsWrites";
import type {
  ChatMessage,
  ChatSession,
  ChatMessageAppendedPayload,
  ChatTurnProgressPayload,
  ChatTurnRetryingPayload,
  ChatTurnStartedPayload,
  ChatTurnCompletedPayload,
  ChatPreparedPayload,
  ChatPreparationFailedPayload,
} from "../types";
import { byTranscriptOrder } from "../utils/transcriptOrder";
import type { useChatInbox } from "./ChatInbox";
import { useChatSessionSettings } from "./useChatSessionSettings";
import type { StartFailure } from "./useStartChat";
import { PENDING_TURN, type useChatTurn } from "./useChatTurn";

/** The chat this view has installed: its transcript, kept up with the hub and the server. */
export function useChatSession({
  initialChatId,
  shown,
  covered,
  onActiveChatChange,
  inbox,
  turn,
}: {
  initialChatId: string | null;
  shown: boolean;
  covered: boolean;
  onActiveChatChange: ((chatSessionId: string | null, failure?: StartFailure) => void) | undefined;
  inbox: ReturnType<typeof useChatInbox>;
  turn: ReturnType<typeof useChatTurn>;
}) {
  const { loaded, markChatRead, refreshHistory, settingsChanged } = inbox;
  const {
    setRetry,
    streamingTurnRef,
    turnRef,
    replacedTurnsRef,
    epochRef,
    pendingSendRef,
    isCurrentTurn,
    setTurnValue,
    applyTurn,
    streamDelta,
    clearStream,
    clearStreamUnlessFrom,
  } = turn;
  const [session, setSession] = useState<ChatSession | null>(null);
  const [messages, setMessages] = useState<ChatMessage[]>([]);
  // Numbers each state read as it goes out, and records the newest one whose
  // answer has been applied. Reads are ordered by what has landed rather than by
  // what has been started, so a read that fails or never comes back cannot
  // silence the answer of one that did.
  const readRef = useRef(0);
  const appliedReadRef = useRef(0);

  // Which visit to a chat view this is. A chat is opened by an awaited read, and
  // the list stays on screen while that read is in flight, so two opens can race:
  // click one chat, then another before the first answers. Without this the slower
  // answer installs its chat over the one the user is now looking at — transcript,
  // turn and all — and the stop button on that view would interrupt a turn in a
  // chat they never opened. Counted rather than compared by id, because the second
  // open may be the same chat as the first; bumped by leaving as well, so an open
  // the user walked away from cannot install itself either, and by deleting the
  // chat an open is on its way for.
  const visitRef = useRef(0);
  // The chat the newest visit is opening, while its read is in flight.
  const openingRef = useRef<{ chatSessionId: string; visit: number } | null>(null);
  // Until the chat this view was mounted on has been opened or has failed to, it
  // shows neither that chat nor the start form. Any later visit ends the wait.
  const [initialChat] = useState(initialChatId);
  const [openingInitial, setOpeningInitial] = useState(initialChat !== null);
  const beginVisit = useCallback(() => {
    setOpeningInitial(false);
    return ++visitRef.current;
  }, []);

  const { connectionState, on, off, invoke } = useSignalR("/hubs/chat");
  const sessionIdRef = useRef<string | null>(null);
  const onActiveChatChangeRef = useRef(onActiveChatChange);
  onActiveChatChangeRef.current = onActiveChatChange;

  // A chat on screen has been read up to its newest message. One behind the chat
  // list filling a narrow panel is not on screen, and neither is one whose frame
  // still shows the history loading in its place.
  const onScreen = shown && !covered && loaded;
  useEffect(() => {
    if (!onScreen || !session || messages.length === 0) return;
    markChatRead(session.id, Math.max(...messages.map((m) => m.sequence)));
  }, [onScreen, session, messages, markChatRead]);

  const upsertMessage = useCallback((message: ChatMessage) => {
    setMessages((prev) =>
      prev.some((m) => m.id === message.id) ? prev : [...prev, message].sort(byTranscriptOrder),
    );
  }, []);

  const {
    settingsReadRef,
    applySettings,
    reloadSettings,
    setPreparation,
    settingsIo,
    changeSettings,
  } = useChatSessionSettings({
    session,
    setSession,
    sessionIdRef,
    settingsChanged,
    refreshHistory,
  });

  // Re-read the chat whenever the client may be holding a belief the server has
  // already contradicted: on every join of its live stream, after a stop the
  // server accepted, and after a send that failed. Nothing else can tell a view
  // that has just loaded, or just come back from an outage, that a turn is still
  // running — or that the one it was watching is long over.
  const refreshActiveState = useCallback(
    async (id: string, forSend = 0) => {
      const epoch = epochRef.current;
      const read = ++readRef.current;
      const settingsRead = ++settingsReadRef.current;
      const view = await chatService.getById(id);
      // A newer read has already answered, so ours is stale by construction: a
      // join and a stop's own reconciliation can be in flight together, and
      // without this the first to answer would win however old it was, leaving a
      // stopped chat holding its stop button. Judged on answers rather than on
      // requests, so a read that fails or never returns takes nothing with it.
      if (read <= appliedReadRef.current) return;
      // Discard an answer about a chat we have left, or one taken before a turn
      // we have since learned about: a snapshot may never overrule a newer fact.
      if (sessionIdRef.current !== id || epochRef.current !== epoch) return;
      // This chat has a send in flight and this is not its read. The request has
      // not come back, so the server may not have registered its turn when this
      // snapshot was taken, and an idle answer would take the controls off a chat
      // that is about to be — or already is — working. Its own read settles it
      // instead. A send waiting in another chat holds nothing back here.
      const pendingSend = pendingSendRef.current;
      if (pendingSend?.chatSessionId === id && pendingSend.send !== forSend) return;
      appliedReadRef.current = read;
      applySettings(view, settingsRead);

      // Merged in one pass, never replaced. The snapshot predates whatever
      // arrived over the hub while it was in flight, so it may add what we
      // missed but must not drop what we know — the new turn's own user message,
      // say. A whole transcript arrives at once here, unlike the single message
      // an append carries, so it is merged as one.
      setMessages((prev) => {
        const known = new Set(prev.map((m) => m.id));
        const missing = view.messages.filter((m) => !known.has(m.id));
        return missing.length === 0 ? prev : [...prev, ...missing].sort(byTranscriptOrder);
      });

      setPreparation(id, view.preparing ?? false, view.preparationError ?? null);
      const named = view.activeTurnId ?? null;
      const active =
        named !== null && replacedTurnsRef.current.has(named) ? turnRef.current : named;
      // A streamed partial belongs to the turn that produced it, and only that
      // turn's own finalized reply replaces it. If the server no longer names
      // that turn, the text on screen is from a turn that has ended.
      clearStreamUnlessFrom(active);
      setTurnValue(active);
    },
    [setTurnValue, setPreparation, applySettings],
  );

  // Join the active chat's group whenever we are connected, and leave it on
  // resume/back so streamed turns only ever reach the chat currently open.
  useEffect(() => {
    if (connectionState !== "connected" || !session?.id) return;
    const id = session.id;
    void (async () => {
      try {
        // The server refuses a chat the caller does not own, so the invocation
        // can reject: log it rather than leaving an unhandled rejection. Nothing
        // to show the user — a chat that is not ours has no turns to stream here,
        // and nothing to re-read either.
        await invoke("SubscribeToChat", id);
      } catch (err) {
        console.error(err);
        return;
      }
      try {
        // Only once the join has taken effect: a turn that ended in the gap
        // between reading and joining would be missed for good.
        await refreshActiveState(id);
      } catch (err) {
        // The view keeps what it had; the next join asks again.
        console.error(err);
      }
    })();
    return () => {
      void invoke("UnsubscribeFromChat", id)?.catch((err) => console.error(err));
    };
  }, [connectionState, session?.id, invoke, refreshActiveState]);

  // Publish the session id so other components (the LoopEditor) can join the same
  // chat group — including a session created or restarted after they mount.
  useEffect(() => {
    setCurrentChatSessionId(session?.id ?? null);
  }, [session?.id]);

  useEffect(() => {
    const onAppended = (msg: { payload: ChatMessageAppendedPayload }) => {
      if (msg.payload.chatSessionId !== sessionIdRef.current) return;
      upsertMessage(msg.payload.message);
      // The transcript takes every finalized message, whichever turn wrote it — an
      // interrupted reply belongs in it as much as a complete one. The streamed
      // partial it replaces is its own, and only its own: a reply finalized by the
      // turn that was displaced says nothing about what the turn now streaming has
      // written, so it must not wipe it.
      if (
        msg.payload.message.role === "assistant" &&
        streamingTurnRef.current === msg.payload.turnId
      ) {
        clearStream();
      }
    };
    const onProgress = (msg: { payload: ChatTurnProgressPayload }) => {
      if (msg.payload.chatSessionId !== sessionIdRef.current) return;
      // Deltas append, so one from a turn that is no longer current would grow
      // the live turn's reply on top of a dead one's.
      if (!isCurrentTurn(msg.payload.turnId)) return;
      streamDelta(msg.payload.turnId, msg.payload.delta);
    };
    const onRetrying = (msg: { payload: ChatTurnRetryingPayload }) => {
      if (msg.payload.chatSessionId !== sessionIdRef.current) return;
      if (!isCurrentTurn(msg.payload.turnId)) return;
      setRetry({ attempt: msg.payload.attempt, maxAttempts: msg.payload.maxAttempts });
    };
    const onStarted = (msg: { payload: ChatTurnStartedPayload }) => {
      if (msg.payload.chatSessionId !== sessionIdRef.current) return;
      // The streamed buffer holds whatever arrived while the turn being replaced
      // was the current one, and deltas append: carrying it over would grow the
      // new turn's reply on top of the old one's. Its own finalized message
      // usually clears it, but that message can be missed in an outage, and a
      // snapshot afterwards sees a partial that matches the running turn and
      // keeps it. Dropped only when the turn really changes, so a start that
      // merely confirms the turn we are already on leaves its text alone.
      clearStreamUnlessFrom(msg.payload.turnId);
      setRetry(null);
      const outgoing = turnRef.current;
      if (outgoing !== null && outgoing !== PENDING_TURN && outgoing !== msg.payload.turnId) {
        replacedTurnsRef.current.add(outgoing);
      }
      applyTurn(msg.payload.turnId);
    };
    const onCompleted = (msg: { payload: ChatTurnCompletedPayload }) => {
      if (msg.payload.chatSessionId !== sessionIdRef.current) return;
      // Only the turn we believe is running can end the turn: hub sends carry no
      // ordering guarantee between turns, so a replaced turn's completion can
      // arrive after its successor has already announced itself.
      if (msg.payload.turnId !== turnRef.current) return;
      clearStream();
      applyTurn(null);
    };

    const onPrepared = (msg: { payload: ChatPreparedPayload }) => {
      if (msg.payload.chatSessionId !== sessionIdRef.current) return;
      setPreparation(msg.payload.chatSessionId, false, null);
    };
    const onPreparationFailed = (msg: { payload: ChatPreparationFailedPayload }) => {
      if (msg.payload.chatSessionId !== sessionIdRef.current) return;
      setPreparation(msg.payload.chatSessionId, false, msg.payload.error);
    };

    on("ChatMessageAppended", onAppended);
    on("ChatTurnProgress", onProgress);
    on("ChatTurnRetrying", onRetrying);
    on("ChatTurnStarted", onStarted);
    on("ChatTurnCompleted", onCompleted);
    on("ChatPrepared", onPrepared);
    on("ChatPreparationFailed", onPreparationFailed);
    return () => {
      off("ChatMessageAppended", onAppended);
      off("ChatTurnProgress", onProgress);
      off("ChatTurnRetrying", onRetrying);
      off("ChatTurnStarted", onStarted);
      off("ChatTurnCompleted", onCompleted);
      off("ChatPrepared", onPrepared);
      off("ChatPreparationFailed", onPreparationFailed);
    };
  }, [on, off, upsertMessage, applyTurn, isCurrentTurn, setPreparation]);

  return {
    session,
    setSession,
    messages,
    setMessages,
    sessionIdRef,
    onActiveChatChangeRef,
    appliedReadRef,
    visitRef,
    openingRef,
    initialChat,
    openingInitial,
    setOpeningInitial,
    beginVisit,
    onScreen,
    refreshActiveState,
    reloadSettings,
    setPreparation,
    settingsIo,
    changeSettings,
  };
}

/** Opening, leaving and resuming a chat in this view, including the one it was mounted on. */
export function useChatOpening({
  chat,
  turn,
  setStartOverride,
  setError,
  refreshHistory,
  setActiveChatId,
  onChatShown,
  onOpenChat,
}: {
  chat: ReturnType<typeof useChatSession>;
  turn: ReturnType<typeof useChatTurn>;
  setStartOverride: (override: boolean) => void;
  setError: (error: string | null) => void;
  refreshHistory: ReturnType<typeof useChatInbox>["refreshHistory"];
  setActiveChatId: ReturnType<typeof useChatInbox>["setActiveChatId"];
  onChatShown: (() => void) | undefined;
  onOpenChat: ((chatSessionId: string, showRequest: boolean) => void) | undefined;
}) {
  const {
    setSession,
    setMessages,
    sessionIdRef,
    onActiveChatChangeRef,
    visitRef,
    openingRef,
    initialChat,
    setOpeningInitial,
    beginVisit,
    reloadSettings,
  } = chat;
  const { replacedTurnsRef, releaseRequestClaims, applyTurn, clearStream } = turn;

  // Drop the in-conversation view for the start form. The chat is retained and
  // resumable — leaving never deletes (ADR-0013). Refresh history so the chat
  // re-sorts to the top with its freshly-derived name.
  const leaveChat = useCallback(() => {
    beginVisit();
    setSession(null);
    setStartOverride(false);
    setMessages([]);
    clearStream();
    applyTurn(null);
    setError(null);
    sessionIdRef.current = null;
    replacedTurnsRef.current = new Set();
    releaseRequestClaims();
    void refreshHistory().catch(() => {});
    setActiveChatId(null);
    onActiveChatChangeRef.current?.(null);
  }, [beginVisit, refreshHistory, applyTurn, releaseRequestClaims, setActiveChatId]);

  // Resume a past chat: load its transcript and continue the same agent session.
  // Resolves whether it was installed. The open this view was mounted on is the one
  // visit that does not end the wait for itself.
  const resumeChat = async (id: string, initial = false) => {
    const visit = initial ? ++visitRef.current : beginVisit();
    openingRef.current = { chatSessionId: id, visit };
    // The open this view was mounted on keeps the error it was handed: a first message that could not be sent.
    if (!initial) setError(null);
    const writesEnded = endedChatSettingsWrites(id);
    try {
      const resumed = await chatService.getById(id);
      // Another chat has been opened since, or the user has gone back to the list:
      // this answer is about a visit that is over and installs nothing.
      if (visitRef.current !== visit) return false;
      setSession(resumed);
      setMessages(resumed.messages);
      clearStream();
      // A chat opened mid-turn shows it running straight away, stop button and
      // all — the transcript is not the only thing being resumed.
      applyTurn(resumed.activeTurnId ?? null);
      sessionIdRef.current = resumed.id;
      replacedTurnsRef.current = new Set();
      // Opened fresh, so it starts with no claim of its own — the same rule from
      // the other end, for a chat entered by any path that did not go via the list.
      releaseRequestClaims();
      setActiveChatId(resumed.id);
      onActiveChatChangeRef.current?.(resumed.id);
      // A write of this chat ended while it opened: its read-back found the chat not open yet and was not applied,
      // and this answer may be older than the write. A write still on its way reads back by itself.
      if (endedChatSettingsWrites(id) !== writesEnded)
        void reloadSettings(id).catch((err) => console.error(err));
      return true;
    } catch (e) {
      if (visitRef.current !== visit) return false;
      setError((e as { message?: string })?.message ?? "Could not open chat.");
      // The view keeps whatever it had installed, which may be no chat at all.
      setActiveChatId(sessionIdRef.current);
      return false;
    } finally {
      if (openingRef.current?.visit === visit) openingRef.current = null;
    }
  };

  // A view that has gone ends its visit, so an open or a start still on its way
  // cannot name its chat as the active one over the view that replaced it.
  useEffect(
    () => () => {
      visitRef.current += 1;
    },
    [],
  );

  // Mount only: a later chat is opened through the list, never by this prop. A view
  // mounted on the start form has no chat, and says so.
  useEffect(() => {
    if (initialChat === null) {
      setActiveChatId(null);
      return;
    }
    let mounted = true;
    void resumeChat(initialChat, true).finally(() => {
      if (mounted) setOpeningInitial(false);
    });
    return () => {
      mounted = false;
    };
  }, []);

  // A narrow panel's list gives way to the chat only once it is there to show, so a
  // chat it would uncover in the meantime is not marked read unseen.
  const openChat = async (id: string) => {
    if (id === sessionIdRef.current) {
      // Already open, so nothing is re-read; an open still on its way is overruled.
      beginVisit();
    } else if (!(await resumeChat(id))) {
      return;
    }
    onChatShown?.();
  };

  const pickChat = (id: string, showRequest: boolean) => {
    // The frame routes a pick to another chat and puts it on screen; the chat this view
    // was mounted on, when it is not installed (its open failed), is retried here.
    const retry = id === initialChat && sessionIdRef.current !== id;
    onOpenChat?.(id, showRequest);
    if (!onOpenChat || retry) void openChat(id);
  };

  return { leaveChat, pickChat };
}
