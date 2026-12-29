import { useEffect, useRef, useState } from "react";
import { aiAgentService, chatService } from "../services/auth";
import type { AiAgent, ActorPermissions, ChatListedItem, ChatSession } from "../types";
import { CHAT_PERMISSIONS } from "../utils/actorPermissions";
import { NEW_CHAT, type useChatInbox } from "./ChatInbox";
import type { useChatSession } from "./useChatSession";
import type { useChatTurn } from "./useChatTurn";
import { errorMessage } from "../utils/errorMessage";

/** A message's open work item, Loop Editor document and Settings section. */
export type MessageContext = [string | null, string | null, string | null];

/** The start form's choices, and starting a chat from them with its first message. */
export function useStartChat({
  shown,
  routesStartedChat,
  setError,
  keepUnsent,
  refreshHistory,
  setActiveChatId,
  chat,
  turn,
}: {
  shown: boolean;
  routesStartedChat: boolean;
  setError: (error: string | null) => void;
  keepUnsent: ReturnType<typeof useChatInbox>["keepUnsent"];
  refreshHistory: ReturnType<typeof useChatInbox>["refreshHistory"];
  setActiveChatId: ReturnType<typeof useChatInbox>["setActiveChatId"];
  chat: ReturnType<typeof useChatSession>;
  turn: ReturnType<typeof useChatTurn>;
}) {
  const {
    session,
    setSession,
    setMessages,
    sessionIdRef,
    visitRef,
    onActiveChatChangeRef,
    openingInitial,
    beginVisit,
  } = chat;
  const { replacedTurnsRef, releaseRequestClaims, applyTurn } = turn;

  // Start form
  const [agents, setAgents] = useState<AiAgent[]>([]);
  const [agentsLoaded, setAgentsLoaded] = useState(false);
  const [providerId, setProviderId] = useState("");
  const [startError, setStartError] = useState<string | null>(null);
  const [starting, setStarting] = useState(false);
  const startingRef = useRef(false);
  const [startRepositories, setStartRepositories] = useState(false);
  const [startPermissions, setStartPermissions] = useState<ActorPermissions>(CHAT_PERMISSIONS);
  const [startItems, setStartItems] = useState<ChatListedItem[]>([]);
  const [startOverride, setStartOverride] = useState(false);

  // Load the AI agents each time the start form is shown: a list kept from before
  // could offer an agent deleted since, and a failed first load is tried again.
  useEffect(() => {
    if (!shown || session || openingInitial) return;
    let cancelled = false;
    void (async () => {
      try {
        const loaded = await aiAgentService.getAll();
        if (cancelled) return;
        setAgents(loaded);
        setAgentsLoaded(true);
        // Keeps the user's pick while it exists, and otherwise pre-selects the default agent.
        setProviderId((picked) =>
          loaded.some((a) => a.id === picked)
            ? picked
            : (loaded.find((a) => a.isDefault)?.id ?? ""),
        );
      } catch {
        if (!cancelled) setError("Could not load AI agents.");
      }
    })();
    return () => {
      cancelled = true;
    };
  }, [shown, session, openingInitial]);

  // Sending the first message starts the chat: it is created with the settings chosen
  // in the folded panel, then the message goes to it. Resolves true once the chat is
  // started, so the box can let go of the draft; false keeps it, with the error shown.
  const startChat = async (
    content: string,
    send: (content: string, target: ChatSession) => Promise<void>,
    messageContext: () => MessageContext,
  ): Promise<boolean> => {
    if (startingRef.current) return false;
    if (!providerId) {
      setStartError("Pick an AI agent first.");
      return false;
    }
    startingRef.current = true;
    setStarting(true);
    const visit = beginVisit();
    setStartError(null);
    try {
      const created = await chatService.start(
        providerId,
        startRepositories,
        startPermissions,
        startPermissions.scope === "selected" ? startItems.map((i) => i.workItemId) : [],
        startOverride,
      );
      // The chat exists now whatever became of this view, and the list outlives the
      // view. Starting a chat sends no inbox hint, and a chat with nothing in it yet
      // has nothing to mark read, so nothing else would put it in the list.
      void refreshHistory().catch((err) => console.error(err));
      const sendFirstMessage = async () => {
        try {
          await chatService.sendMessage(created.id, content, ...messageContext());
        } catch (e) {
          const error = errorMessage(e, "Could not send message.");
          keepUnsent(created.id, { draft: content, error });
        }
      };
      if (visitRef.current !== visit) {
        // The user has gone to another chat while this one was starting. The chat stands
        // in the list and the message still goes to it; nothing is installed or routed.
        await sendFirstMessage();
        return true;
      }
      setStartPermissions(CHAT_PERMISSIONS);
      setStartItems([]);
      setStartOverride(false);
      if (routesStartedChat) {
        // The view the route brings reads the chat, turn included, and takes back
        // a message that could not be sent.
        await sendFirstMessage();
        // Left for another view while the message was on its way: the chat stands in the
        // list, and the route is not moved back to it.
        if (visitRef.current !== visit) return true;
        onActiveChatChangeRef.current?.(created.id);
        return true;
      }
      setSession(created);
      setMessages(created.messages);
      applyTurn(created.activeTurnId ?? null);
      sessionIdRef.current = created.id;
      replacedTurnsRef.current = new Set();
      releaseRequestClaims();
      setActiveChatId(created.id);
      onActiveChatChangeRef.current?.(created.id);
      await send(content, created);
      return true;
    } catch (e) {
      const error = errorMessage(e, "Could not start chat.");
      if (visitRef.current === visit) setStartError(error);
      else keepUnsent(NEW_CHAT, { draft: content, error });
      return false;
    } finally {
      startingRef.current = false;
      setStarting(false);
    }
  };

  return {
    agents,
    agentsLoaded,
    providerId,
    setProviderId,
    startError,
    setStartError,
    starting,
    startRepositories,
    setStartRepositories,
    startPermissions,
    setStartPermissions,
    startItems,
    setStartItems,
    startOverride,
    setStartOverride,
    startChat,
  };
}
