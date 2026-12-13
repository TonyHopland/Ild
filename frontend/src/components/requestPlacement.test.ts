import { describe, expect, test } from "vite-plus/test";
import { placeActionRequests, placeChatRequests } from "./requestPlacement";
import { makeRequest } from "../test-support.requests";
import type { AiRequest, ChatMessage, RunConversationMessage } from "../types";

function message(sequence: number): ChatMessage {
  const role = sequence % 2 === 0 ? "user" : "assistant";
  return { id: `m${sequence}`, role, content: "", interrupted: false, sequence, createdAt: "" };
}

function fromChat(id: string, chatReplySequence: number | null, createdAt?: string): AiRequest {
  const request = makeRequest({ id });
  return {
    ...request,
    ...(createdAt ? { createdAt } : {}),
    requester: { ...request.requester, kind: "chat", id: "s1", chatReplySequence },
  };
}

function fromRun(id: string, runId: string, runNodeId: string | null): AiRequest {
  const request = makeRequest({ id });
  return { ...request, requester: { ...request.requester, id: runId, runNodeId } };
}

const ids = (list: { id: string }[] | undefined) => (list ?? []).map((p) => p.id);

describe("placeChatRequests", () => {
  test("a card whose reply has landed follows it, even as the transcript's last message", () => {
    const placed = placeChatRequests([message(0), message(1)], [fromChat("p", 1)]);

    expect(ids(placed.afterMessage.get("m1"))).toEqual(["p"]);
    expect(placed.tail).toEqual([]);
  });

  test("a card naming a reply older than every loaded message goes before them all", () => {
    const placed = placeChatRequests([message(4), message(5)], [fromChat("p", 2)]);

    expect(ids(placed.head)).toEqual(["p"]);
    expect(placed.afterMessage.size).toBe(0);
  });

  test("a card whose reply is still in flight, or that names none, goes after the transcript", () => {
    const placed = placeChatRequests(
      [message(0), message(1)],
      [fromChat("unanchored", null), fromChat("inflight", 3)],
    );

    expect(ids(placed.tail)).toEqual(["inflight", "unanchored"]);
  });

  test("follows the server's clock below the millisecond, not the ids", () => {
    const later = fromChat("a", 1, "2026-09-26T10:00:00.0004002Z");
    const earlier = fromChat("b", 1, "2026-09-26T10:00:00.0004001Z");

    const placed = placeChatRequests([message(0), message(1)], [later, earlier]);

    expect(ids(placed.afterMessage.get("m1"))).toEqual(["b", "a"]);
  });
});

function turn(id: number, runNodeId: string): RunConversationMessage {
  return {
    id,
    runId: "run-1",
    runNodeId,
    role: "ai",
    name: "Coder",
    text: "",
    timestamp: "2026-10-01T09:00:00Z",
  };
}

describe("placeActionRequests", () => {
  const turns = [turn(1, "exec-1"), turn(2, "exec-2"), turn(3, "exec-1")];

  test("a request follows the last turn of the step of this run that asked", () => {
    const placed = placeActionRequests("run-1", turns, [fromRun("p", "run-1", "exec-1")]);

    expect(ids(placed.afterTurn.get(2))).toEqual(["p"]);
    expect(placed.end).toEqual([]);
  });

  test("a request whose step has no turn yet follows the live bubble", () => {
    const placed = placeActionRequests("run-1", turns, [fromRun("p", "run-1", "exec-9")]);

    expect(ids(placed.live)).toEqual(["p"]);
  });

  test("a request from another run, a chat or a grant, or naming no step, closes the thread", () => {
    const placed = placeActionRequests("run-1", turns, [
      fromRun("other-run", "run-2", "exec-1"),
      fromRun("no-step", "run-1", null),
      fromChat("chat", 1),
    ]);

    expect(ids(placed.end).sort()).toEqual(["chat", "no-step", "other-run"]);
    expect(placed.afterTurn.size).toBe(0);
  });
});
