import type { AiRequest, ChatMessage, RunConversationMessage } from "../types";
import { compareCreatedAt } from "../utils/createdAt";

/** Oldest first, by the server's clock, then by id. */
function byCreation(a: AiRequest, b: AiRequest): number {
  return compareCreatedAt(a.createdAt, b.createdAt) || (a.id < b.id ? -1 : a.id > b.id ? 1 : 0);
}

function push<K, P>(slots: Map<K, P[]>, key: K, request: P) {
  const slot = slots.get(key);
  if (slot) slot.push(request);
  else slots.set(key, [request]);
}

function lastIndexWhere<T>(items: T[], match: (item: T) => boolean): number {
  for (let i = items.length - 1; i >= 0; i--) if (match(items[i])) return i;
  return -1;
}

function sortSlots<K>(slots: Map<K, AiRequest[]>) {
  for (const slot of slots.values()) slot.sort(byCreation);
}

export interface ChatPlacement {
  /** The cards that name a reply older than every message: before the transcript. */
  head: AiRequest[];
  /** The cards that follow each message, by message id. */
  afterMessage: Map<string, AiRequest[]>;
  /**
   * The cards after the whole transcript: those whose reply has not landed
   * yet, then those that name no reply.
   */
  tail: AiRequest[];
}

/**
 * Where a chat's cards go among its `messages` (sorted by sequence). A card
 * follows the last message at or before the reply it names. While that reply
 * is still in flight nothing follows it yet, so the card goes to the tail,
 * which renders after the streaming text, where the reply will land.
 */
export function placeChatRequests(messages: ChatMessage[], requests: AiRequest[]): ChatPlacement {
  const head: AiRequest[] = [];
  const afterMessage = new Map<string, AiRequest[]>();
  const pending: AiRequest[] = [];
  const unanchored: AiRequest[] = [];
  for (const request of requests) {
    const anchor = request.requester.chatReplySequence;
    if (anchor == null) {
      unanchored.push(request);
      continue;
    }
    const at = lastIndexWhere(messages, (m) => m.sequence <= anchor);
    if (at < 0 && messages.length > 0) head.push(request);
    else if (at >= 0 && (messages[at].sequence === anchor || at < messages.length - 1))
      push(afterMessage, messages[at].id, request);
    else pending.push(request);
  }
  sortSlots(afterMessage);
  return {
    head: head.sort(byCreation),
    afterMessage,
    tail: [...pending.sort(byCreation), ...unanchored.sort(byCreation)],
  };
}

export interface ActionPlacement {
  /** The cards that follow each conversation turn, by its index. */
  afterTurn: Map<number, AiRequest[]>;
  /** The cards whose step has no turn yet: they follow the live bubble. */
  live: AiRequest[];
  /** The cards that name no step of this run: they close the thread. */
  end: AiRequest[];
}

/**
 * Where the requests about a work item, or that its runs asked, go in the Action
 * thread of run `runId`, whose conversation is `messages`. A card follows the
 * last turn of the step of this run that asked. Every other request has no turn
 * here (another run's, a chat's, a grant's), so it closes the thread, where it
 * can still be decided.
 */
export function placeActionRequests(
  runId: string | null,
  messages: RunConversationMessage[],
  requests: AiRequest[],
): ActionPlacement {
  const afterTurn = new Map<number, AiRequest[]>();
  const live: AiRequest[] = [];
  const end: AiRequest[] = [];
  for (const request of requests) {
    const { requester } = request;
    const step = requester.runNodeId;
    if (requester.kind !== "run" || !step || requester.id !== runId) {
      end.push(request);
      continue;
    }
    const turn = lastIndexWhere(messages, (m) => m.runNodeId === step);
    if (turn >= 0) push(afterTurn, turn, request);
    else live.push(request);
  }
  sortSlots(afterTurn);
  return { afterTurn, live: live.sort(byCreation), end: end.sort(byCreation) };
}
