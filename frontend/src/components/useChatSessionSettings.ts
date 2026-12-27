import { useCallback, useEffect, useRef } from "react";
import { chatService, type ChatSettingsChange } from "../services/auth";
import {
  changeChatSettings,
  onChatSettingsWritten,
  type ChatSettingsIo,
} from "../services/chatSettingsWrites";
import type { ChatSession } from "../types";
import type { useChatInbox } from "./ChatInbox";

/** The open chat's settings and its container's preparation, as last read or changed. */
export function useChatSessionSettings({
  session,
  setSession,
  sessionIdRef,
  settingsChanged,
  refreshHistory,
}: {
  session: ChatSession | null;
  setSession: React.Dispatch<React.SetStateAction<ChatSession | null>>;
  sessionIdRef: React.RefObject<string | null>;
  settingsChanged: ReturnType<typeof useChatInbox>["settingsChanged"];
  refreshHistory: ReturnType<typeof useChatInbox>["refreshHistory"];
}) {
  // The chat's settings as the server holds them now. Only these parts of the open chat are taken from a read,
  // so a transcript it carries never disturbs the one on screen. Reads are ordered like the history's: an answer
  // lands only if no newer one already has.
  const settingsReadRef = useRef(0);
  const appliedSettingsReadRef = useRef(0);
  const applySettings = useCallback((view: ChatSession, read: number) => {
    // A read of a chat that is not open, after a save in the background, must not outrank one of the open chat.
    if (sessionIdRef.current !== view.id || read <= appliedSettingsReadRef.current) return;
    appliedSettingsReadRef.current = read;
    setSession((prev) =>
      prev && prev.id === view.id
        ? {
            ...prev,
            tools: view.tools,
            permissions: view.permissions,
            overrideWorkItemPermissions: view.overrideWorkItemPermissions,
            selectedItems: view.selectedItems,
            followedItems: view.followedItems,
            settingChanges: view.settingChanges,
            aiProviderId: view.aiProviderId,
            agentMissing: view.agentMissing,
            agentReplaceable: view.agentReplaceable,
          }
        : prev,
    );
  }, []);
  const reloadSettings = useCallback(
    async (id: string) => {
      const read = ++settingsReadRef.current;
      applySettings(await chatService.getById(id), read);
    },
    [applySettings],
  );

  const setPreparation = useCallback((id: string, preparing: boolean, error: string | null) => {
    setSession((prev) =>
      prev?.id === id &&
      (prev.preparing ?? false) === preparing &&
      (prev.preparationError ?? null) === error
        ? prev
        : prev?.id === id
          ? { ...prev, preparing, preparationError: error }
          : prev,
    );
  }, []);

  // Another window, or this one, changed the open chat's settings: read them again.
  useEffect(() => {
    if (!settingsChanged || settingsChanged.chatSessionId !== sessionIdRef.current) return;
    void reloadSettings(settingsChanged.chatSessionId).catch((err) => console.error(err));
  }, [settingsChanged, reloadSettings]);

  const settingsIo: ChatSettingsIo = {
    update: (id, change) => chatService.updateSettings(id, change),
    refreshHistory,
  };
  const changeSettings = (change: ChatSettingsChange) =>
    session ? changeChatSettings(session.id, change, settingsIo) : Promise.resolve();
  useEffect(() => onChatSettingsWritten(reloadSettings), [reloadSettings]);

  return {
    settingsReadRef,
    applySettings,
    reloadSettings,
    setPreparation,
    settingsIo,
    changeSettings,
  };
}
