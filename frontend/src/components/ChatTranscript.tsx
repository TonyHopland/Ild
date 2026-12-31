import { memo, useEffect, type ReactNode } from "react";
import MarkdownRenderer from "./MarkdownRenderer";
import RequestCard from "./RequestCard";
import { nextPendingRequest, placeChatRequests, type RequestPosition } from "./requestPlacement";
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

const Message = memo(function Message({ message }: { message: ChatMessage }) {
  const isEvent = message.role === "event";
  return (
    <div
      className={`chat-msg chat-msg-${message.role}`}
      role={isEvent ? "note" : undefined}
      aria-label={isEvent ? "System event" : undefined}
    >
      <div className="chat-msg-meta">
        {SENDER[message.role]} · <ShortTime at={message.createdAt} />
      </div>
      <MarkdownRenderer content={message.content} className="chat-msg-content" />
      {message.interrupted && <span className="chat-interrupted">interrupted</span>}
    </div>
  );
});

const HIGHLIGHT_MS = 2000;
const highlightTimers = new WeakMap<HTMLElement, number>();

/** Marks the card for a moment; again from the start when it is already marked. */
function highlight(card: HTMLElement) {
  window.clearTimeout(highlightTimers.get(card));
  delete card.dataset.revealed;
  // Reading the layout between the two restarts the CSS animation.
  card.getBoundingClientRect();
  card.dataset.revealed = "";
  highlightTimers.set(
    card,
    window.setTimeout(() => delete card.dataset.revealed, HIGHLIGHT_MS),
  );
}

/** What the chat list's "Needs you" mark asks of one chat's transcript. */
export interface RequestReveal {
  chatSessionId: string;
  /** Counts the clicks, so each one scrolls again. */
  click: number;
  /** The last click has no card shown for it yet. */
  pending: boolean;
  /** The request shown last; the next click goes to the one after it. */
  shown: RequestPosition | null;
}

/**
 * One chat's transcript with the requests it made, each after the reply of the turn that made it,
 * then the reply still streaming. Render it keyed by the chat's id.
 *
 * Everything is one keyed list, so a card that moves to a new slot (its reply
 * landing) is moved rather than remounted, and keeps a decision in progress.
 */
function ChatTranscript({
  chatSessionId,
  messages,
  streaming,
  settingChanges = [],
  revealGlobalProposalId,
  requestReveal,
  onRequestShown,
  scrollToCard,
}: {
  chatSessionId: string;
  messages: ChatMessage[];
  streaming: string;
  /** What the operator changed in the chat's settings, shown among the messages by time. */
  settingChanges?: ChatSettingChange[];
  /** The global variable suggestion a link points at, scrolled to once its card shows. */
  revealGlobalProposalId?: string | null;
  requestReveal?: RequestReveal | null;
  /** The click is answered: with the request scrolled to, or null when none is pending. */
  onRequestShown?: (click: number, request: RequestPosition | null) => void;
  /** Scrolls the transcript to a card and leaves it there. */
  scrollToCard: (card: HTMLElement) => void;
}) {
  const { requests, refresh } = useRequests({ chatSessionId });
  const { head, afterMessage, tail } = placeChatRequests(messages, requests ?? []);
  const click = requestReveal?.pending ? requestReveal.click : null;
  const wanted =
    click !== null && requests
      ? nextPendingRequest(requests, requestReveal?.shown ?? null)
      : undefined;
  const noneWaiting = click !== null && requests !== undefined && wanted === undefined;
  useEffect(() => {
    if (noneWaiting) onRequestShown?.(click, null);
  }, [noneWaiting, click, onRequestShown]);

  const revealCard = (card: HTMLElement) => {
    scrollToCard(card);
    highlight(card);
  };
  const cards = (list: AiRequest[] = []) =>
    list.map((request) => {
      const asked = request.id === wanted?.id;
      return (
        <RequestCard
          key={`request:${request.id}`}
          request={request}
          onSettled={refresh}
          reveal={
            asked
              ? (card) => {
                  revealCard(card);
                  onRequestShown?.(click!, { id: request.id, createdAt: request.createdAt });
                }
              : request.id === revealGlobalProposalId
                ? revealCard
                : undefined
          }
          revealKey={asked ? click! : undefined}
        />
      );
    });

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
    entries.push(
      ...changesBefore(m.createdAt),
      <Message key={`message:${m.id}`} message={m} />,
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

export default memo(ChatTranscript);
