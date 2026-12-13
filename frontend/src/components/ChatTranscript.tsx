import type { ReactNode } from "react";
import MarkdownRenderer from "./MarkdownRenderer";
import RequestCard from "./RequestCard";
import { placeChatRequests } from "./requestPlacement";
import { useRequests } from "../hooks/useRequests";
import type { AiRequest, ChatMessage, ChatSettingChange } from "../types";

const ShortTime = ({ at }: { at: string }) => (
  <time dateTime={at} title={new Date(at).toLocaleString()}>
    {new Date(at).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" })}
  </time>
);

const SENDER: Record<ChatMessage["role"], string> = {
  user: "You",
  assistant: "AI",
  event: "Work item update",
};

/** One change to the chat's settings as a line in the transcript: what it was, what it became, and when. */
const settingChangeLine = (c: ChatSettingChange) => (
  <div key={`setting:${c.id}`} className="chat-setting-change">
    {c.setting}: {c.oldValue} → {c.newValue} · <ShortTime at={c.at} />
  </div>
);

const revealCard = (card: HTMLElement) => card.scrollIntoView?.({ block: "center" });

/**
 * One chat's transcript with the requests it made, each after the reply of the turn that made it,
 * then the reply still streaming. Render it keyed by the chat's id.
 *
 * Everything is one keyed list, so a card that moves to a new slot (its reply
 * landing) is moved rather than remounted, and keeps a decision in progress.
 */
export default function ChatTranscript({
  chatSessionId,
  messages,
  streaming,
  settingChanges = [],
  revealGlobalProposalId,
}: {
  chatSessionId: string;
  messages: ChatMessage[];
  streaming: string;
  /** What the operator changed in the chat's settings, shown among the messages by time. */
  settingChanges?: ChatSettingChange[];
  /** The global variable suggestion a link points at, scrolled to once its card shows. */
  revealGlobalProposalId?: string | null;
}) {
  const { requests, refresh } = useRequests({ chatSessionId });
  const { head, afterMessage, tail } = placeChatRequests(messages, requests ?? []);
  const cards = (list: AiRequest[] = []) =>
    list.map((request) => (
      <RequestCard
        key={`request:${request.id}`}
        request={request}
        onSettled={refresh}
        reveal={request.id === revealGlobalProposalId ? revealCard : undefined}
      />
    ));

  const entries: ReactNode[] = [...cards(head)];
  const pendingChanges = [...settingChanges].sort((a, b) => Date.parse(a.at) - Date.parse(b.at));
  const changesBefore = (at: string) => {
    const due: ReactNode[] = [];
    while (pendingChanges.length > 0 && Date.parse(pendingChanges[0].at) <= Date.parse(at)) {
      due.push(settingChangeLine(pendingChanges.shift()!));
    }
    return due;
  };
  for (const m of messages) {
    const isEvent = m.role === "event";
    entries.push(
      ...changesBefore(m.createdAt),
      <div
        key={`message:${m.id}`}
        className={`chat-msg chat-msg-${m.role}`}
        role={isEvent ? "note" : undefined}
        aria-label={isEvent ? "System event" : undefined}
      >
        <div className="chat-msg-meta">
          {SENDER[m.role]} · <ShortTime at={m.createdAt} />
        </div>
        <MarkdownRenderer content={m.content} className="chat-msg-content" />
        {m.interrupted && <span className="chat-interrupted">interrupted</span>}
      </div>,
      ...cards(afterMessage.get(m.id)),
    );
  }
  entries.push(...pendingChanges.splice(0).map(settingChangeLine));
  if (streaming) {
    entries.push(
      <div key="streaming" className="chat-msg chat-msg-assistant chat-msg-streaming">
        <MarkdownRenderer content={streaming} className="chat-msg-content" />
      </div>,
    );
  }
  entries.push(...cards(tail));
  return <>{entries}</>;
}
