import { useState, useEffect, useRef, type RefObject } from "react";
import { useSignalR } from "../../hooks/useSignalR";
import { setOpenLoopProvider } from "../../utils/openLoopDocument";
import { getCurrentChatSessionId, subscribeChatSessionId } from "../../services/chatSessionStore";
import type { ChatLoopUpdatePayload, LoopTemplate, LoopTemplateExport } from "../../types";
import { logHubError } from "../../hooks/hubError";

/** The chat hub connection and the chat session the user is in. */
export function useLoopChatSession() {
  // Loop editor context (ADR-0011): subscribe to the chat hub directly so an AI
  // edit lands on this canvas, and track the user's chat session so we only act on
  // our own session's events. The id comes from the shared store ChatBubble
  // publishes to, so a session started — or restarted — after this editor mounts
  // still re-joins the correct group (seed at mount, then react to every change).
  const {
    connectionState: chatConnectionState,
    on: onChat,
    off: offChat,
    invoke: invokeChat,
  } = useSignalR("/hubs/chat");
  const [chatSessionId, setChatSessionId] = useState<string | null>(() =>
    getCurrentChatSessionId(),
  );
  const chatSessionIdRef = useRef<string | null>(null);
  chatSessionIdRef.current = chatSessionId;

  useEffect(() => {
    // Return the unsubscribe so the module-level listener is removed on unmount.
    return subscribeChatSessionId(setChatSessionId);
  }, []);

  return {
    chatConnectionState,
    onChat,
    offChat,
    invokeChat,
    chatSessionId,
    chatSessionIdRef,
  };
}

interface LoopChatContextOptions {
  session: ReturnType<typeof useLoopChatSession>;
  buildExportData: () => LoopTemplateExport;
  selectedTemplateRef: RefObject<LoopTemplate | null>;
  isNewTemplateRef: RefObject<boolean>;
  createdFromNewCanvasRef: RefObject<string | null>;
  applyLoopDocument: (rawDocument: string) => void;
}

/** Exposes the open loop to the chat and applies the edits the chat hub pushes back. */
export function useLoopChatContext({
  session: { chatConnectionState, onChat, offChat, invokeChat, chatSessionId, chatSessionIdRef },
  buildExportData,
  selectedTemplateRef,
  isNewTemplateRef,
  createdFromNewCanvasRef,
  applyLoopDocument,
}: LoopChatContextOptions) {
  // --- Loop editor context (ADR-0011) ---
  // While a loop is open, expose its live document to the chat bubble (which sends
  // it with each message) and apply AI edits the chat hub pushes back. Only the
  // human Save persists — applying an edit mutates transient canvas state only.

  // Register the live-loop getter for the duration of the mount. It returns null
  // when nothing is open so a message sent from an empty editor carries no loop.
  useEffect(() => {
    setOpenLoopProvider(() =>
      selectedTemplateRef.current || isNewTemplateRef.current || createdFromNewCanvasRef.current
        ? buildExportData()
        : null,
    );
    return () => setOpenLoopProvider(null);
  }, [buildExportData]);

  // Join the current session's hub group, and leave it when the id changes (e.g.
  // the user ends one session and starts another) so we never linger on a stale
  // group or miss the new one.
  useEffect(() => {
    if (chatConnectionState !== "connected" || !chatSessionId) return;
    // The server refuses a chat the caller does not own, so the invocation can
    // reject: log it rather than leaving an unhandled rejection.
    void invokeChat("SubscribeToChat", chatSessionId)?.catch((err) => logHubError(err));
    return () => {
      void invokeChat("UnsubscribeFromChat", chatSessionId)?.catch((err) => logHubError(err));
    };
  }, [chatConnectionState, chatSessionId, invokeChat]);

  useEffect(() => {
    const onLoopUpdate = (msg: { payload: ChatLoopUpdatePayload }) => {
      if (msg.payload.chatSessionId !== chatSessionIdRef.current) return;
      applyLoopDocument(msg.payload.document);
    };
    onChat("ChatLoopUpdate", onLoopUpdate);
    return () => offChat("ChatLoopUpdate", onLoopUpdate);
  }, [onChat, offChat, applyLoopDocument]);
}
