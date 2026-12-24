import { useEffect, useRef, useState } from "react";
import type { ChatMessage, ChatSettingChange } from "../types";
import { ChatComposer } from "./ChatComposer";
import { WorkingDot } from "./ChatMarks";
import { ChatPanelStage } from "./ChatPanelStage";
import ChatTranscript, { type RequestReveal } from "./ChatTranscript";
import type { RequestPosition } from "./requestPlacement";

/**
 * The open chat: its transcript and the message being typed. Keyed by the chat, so
 * a draft belongs to the chat it was typed in and goes when the user leaves it. It
 * stays mounted, showing nothing, while the chat list covers a narrow panel, so a
 * resize across the breakpoint keeps the draft.
 */
export function ChatConversation({
  chatSessionId,
  covered,
  messages,
  streaming,
  retry,
  revealGlobalProposalId,
  requestReveal,
  onRequestShown,
  scrollToCard,
  busy,
  stopping,
  preparing,
  preparationError,
  settingChanges,
  settings,
  settingsError,
  onDismissSettingsError,
  scrollRef,
  contentRef,
  showJump,
  onJumpToBottom,
  onSend,
  onStop,
  restoredDraft,
  onDraftRestored,
  missingAgent,
}: {
  chatSessionId: string;
  covered: boolean;
  messages: ChatMessage[];
  streaming: string;
  /** The agent is waiting to retry a temporary provider fault, until text arrives or the turn ends. */
  retry: { attempt: number; maxAttempts: number } | null;
  revealGlobalProposalId: string | null;
  requestReveal: RequestReveal | null;
  onRequestShown: (click: number, request: RequestPosition | null) => void;
  scrollToCard: (card: HTMLElement) => void;
  busy: boolean;
  stopping: boolean;
  preparing: boolean;
  preparationError: string | null;
  settingChanges: ChatSettingChange[];
  /** The chat's settings, behind a toggle above the transcript and opening over it. */
  settings: React.ReactNode;
  /** Why the last settings change failed; shown outside the folded settings so it is seen and announced. */
  settingsError: string | null;
  onDismissSettingsError: () => void;
  scrollRef: React.RefObject<HTMLDivElement | null>;
  contentRef: React.RefObject<HTMLDivElement | null>;
  /** The transcript has content below the view. */
  showJump: boolean;
  onJumpToBottom: () => void;
  onSend: (content: string) => void;
  onStop: () => void;
  /** A message that could not be sent, put back into the box if it is empty. */
  restoredDraft: string | null;
  /** The box has taken it, or holds something else: it is not to be put back again. */
  onDraftRestored: () => void;
  /** Set when the chat's agent has been deleted, so that nothing can be sent. */
  missingAgent: React.ReactNode;
}) {
  const [draft, setDraft] = useState("");
  const lastSent = useRef<string | null>(null);

  useEffect(() => {
    if (restoredDraft === null) return;
    setDraft((current) => (current === "" ? restoredDraft : current));
    onDraftRestored();
  }, [restoredDraft, onDraftRestored]);

  // A message the failed preparation could not carry goes back into an empty box to be sent again.
  useEffect(() => {
    if (preparationError === null || lastSent.current === null) return;
    const message = lastSent.current;
    lastSent.current = null;
    setDraft((current) => (current === "" ? message : current));
  }, [preparationError]);

  if (covered) return null;

  return (
    <div className="chat-panel-content">
      {settingsError && (
        <span className="chat-error" role="alert">
          {settingsError}
          <button type="button" className="chat-error-dismiss" onClick={onDismissSettingsError}>
            Dismiss
          </button>
        </span>
      )}
      <ChatPanelStage settings={settings} onJumpToBottom={showJump ? onJumpToBottom : undefined}>
        <div className="chat-panel-body" ref={scrollRef}>
          <div className="chat-panel-transcript" ref={contentRef}>
            <ChatTranscript
              chatSessionId={chatSessionId}
              messages={messages}
              streaming={streaming}
              settingChanges={settingChanges}
              revealGlobalProposalId={revealGlobalProposalId}
              requestReveal={requestReveal}
              onRequestShown={onRequestShown}
              scrollToCard={scrollToCard}
            />
            {/* Visible for the whole turn — including while text streams — so it
              is clear the agent is still working rather than done. */}
            {preparing && (
              <div className="chat-muted chat-typing" role="status">
                Preparing container…
                <WorkingDot decorative />
              </div>
            )}
            {preparationError !== null && (
              <div className="chat-error" role="alert">
                The chat's container could not be prepared: {preparationError}
              </div>
            )}
            {busy && (
              <div className="chat-muted chat-typing" role="status">
                {streaming
                  ? "Responding"
                  : retry
                    ? `Provider error, retrying (${retry.attempt} of ${retry.maxAttempts})`
                    : "Thinking"}
                <WorkingDot decorative />
              </div>
            )}
          </div>
        </div>
      </ChatPanelStage>

      {missingAgent}
      <ChatComposer
        draft={draft}
        setDraft={setDraft}
        sendDisabled={missingAgent !== null}
        onSend={(content) => {
          setDraft("");
          lastSent.current = content;
          onJumpToBottom();
          onSend(content);
        }}
        stop={busy ? { stopping, onStop } : undefined}
      />
    </div>
  );
}
