import { useState } from "react";
import { Link } from "react-router";
import type { AiAgent } from "../types";
import { agentLabel } from "../utils/agentLabel";
import { ROUTES } from "../utils/constants";
import { ChatComposer } from "./ChatComposer";
import { NEW_CHAT, useUnsentMessage } from "./ChatInbox";
import { ChatPanelStage } from "./ChatPanelStage";

/**
 * A new chat, laid out like an open one: an empty transcript, the message box and the
 * settings folded behind their toggle. Sending the first message starts the chat.
 */
export function ChatStart({
  settings,
  agents,
  agentsLoaded,
  providerId,
  onProviderChange,
  error,
  starting,
  onStart,
  onSendError,
  initialDraft = "",
}: {
  settings: React.ReactNode;
  agents: AiAgent[];
  /** Whether the agents have been fetched, so an empty list means none are set up. */
  agentsLoaded: boolean;
  providerId: string;
  onProviderChange: (id: string) => void;
  error: string | null;
  starting: boolean;
  /** Starts the chat and sends the message; resolves true once it has, so the draft can go. */
  onStart: (content: string) => Promise<boolean>;
  /** Why a message put back into the box could not be sent. */
  onSendError: (error: string) => void;
  /** What the message box holds when the form opens. */
  initialDraft?: string;
}) {
  const [draft, setDraft] = useState(initialDraft);
  useUnsentMessage(NEW_CHAT, setDraft, onSendError);
  const noAgents = agentsLoaded && agents.length === 0;

  return (
    <div className="chat-panel-content" role="group" aria-label="New chat">
      <ChatPanelStage settings={settings}>
        <div className="chat-panel-body" />
      </ChatPanelStage>
      {error && (
        <div className="chat-error" role="alert">
          {error}
        </div>
      )}
      {noAgents ? (
        <div className="chat-muted chat-start-hint">
          No AI agents configured. <Link to={ROUTES.AI_PROVIDERS}>Set one up</Link> to start a chat.
        </div>
      ) : (
        <ChatComposer
          draft={draft}
          setDraft={setDraft}
          sendDisabled={starting}
          onSend={(content) =>
            void onStart(content).then((started) => {
              // Anything typed while the chat started stays.
              if (started) setDraft((current) => (current.trim() === content ? "" : current));
            })
          }
          leading={
            <select
              className="chat-select chat-provider-select"
              aria-label="AI agent"
              value={providerId}
              onChange={(e) => onProviderChange(e.target.value)}
            >
              <option value="">Agent…</option>
              {agents.map((a) => (
                <option key={a.id} value={a.id}>
                  {agentLabel(a)}
                </option>
              ))}
            </select>
          }
        />
      )}
    </div>
  );
}
