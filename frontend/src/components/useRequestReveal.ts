import { useCallback, useState } from "react";
import type { RequestReveal } from "./ChatTranscript";
import type { RequestPosition } from "./requestPlacement";

/** The request a "Needs you" click asked to see, and how far showing it has got. */
export function useRequestReveal(initialShowRequest: boolean, initialChatId: string | null) {
  // Held here, not in the transcript, which a narrow panel unmounts behind the chat list.
  const [requestReveal, setRequestReveal] = useState<RequestReveal | null>(() =>
    initialShowRequest && initialChatId !== null
      ? { chatSessionId: initialChatId, click: 1, pending: true, shown: null }
      : null,
  );
  const askForRequest = (chatSessionId: string) =>
    setRequestReveal((last) => ({
      chatSessionId,
      click: (last?.click ?? 0) + 1,
      pending: true,
      shown: last?.chatSessionId === chatSessionId ? last.shown : null,
    }));
  /** Drops a click not yet answered; with a chat named, only one meant for that chat. */
  const cancelRequestReveal = (chatSessionId?: string | null) =>
    setRequestReveal((last) =>
      last?.pending && (chatSessionId === undefined || last.chatSessionId === chatSessionId)
        ? { ...last, pending: false }
        : last,
    );
  const onRequestShown = useCallback((click: number, request: RequestPosition | null) => {
    setRequestReveal((last) =>
      last?.click === click ? { ...last, pending: false, shown: request ?? last.shown } : last,
    );
  }, []);

  return { requestReveal, askForRequest, cancelRequestReveal, onRequestShown };
}
