import { describe, expect, test } from "vite-plus/test";
import { nextPendingRequest, placeActionRequests, placeChatRequests } from "./requestPlacement";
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
    expect(placed.head).toEqual([]);
  });

  test("a request whose step has no turn yet follows the live bubble", () => {
    const placed = placeActionRequests("run-1", turns, [fromRun("p", "run-1", "exec-9")]);

    expect(ids(placed.live)).toEqual(["p"]);
  });

  const timed = (id: string, createdAt: string, request: AiRequest = fromChat(id, null)) => ({
    ...request,
    id,
    createdAt,
  });

  test("a request that names no step goes after the last turn older than it, among later turns", () => {
    const timedTurns = turns.map((t, i) => ({ ...t, timestamp: `2026-10-01T09:0${i}:00Z` }));
    const between = placeActionRequests("run-1", timedTurns, [
      timed("chat", "2026-10-01T09:00:30Z"),
      timed("other-run", "2026-10-01T09:00:30Z", fromRun("x", "run-2", "exec-1")),
      timed("no-step", "2026-10-01T09:00:30Z", fromRun("x", "run-1", null)),
    ]);
    expect(ids(between.afterTurn.get(0)).sort()).toEqual(["chat", "no-step", "other-run"]);
    expect(between.live).toEqual([]);
    expect(between.head).toEqual([]);
  });

  test("a request older than every turn goes in the head", () => {
    const placed = placeActionRequests("run-1", turns, [timed("old", "2026-10-01T08:00:00Z")]);

    expect(ids(placed.head)).toEqual(["old"]);
  });

  test("a request newer than every turn, or in a thread with no turns, follows the live bubble", () => {
    const newer = timed("new", "2026-10-01T10:00:00Z");

    expect(ids(placeActionRequests("run-1", turns, [newer]).live)).toEqual(["new"]);
    expect(ids(placeActionRequests("run-1", [], [newer]).live)).toEqual(["new"]);
  });

  test("times that differ only below the millisecond still order correctly", () => {
    const sub = [
      { ...turn(1, "exec-1"), timestamp: "2026-10-01T09:00:00.0004001Z" },
      { ...turn(2, "exec-2"), timestamp: "2026-10-01T09:00:00.0004003Z" },
    ];
    const placed = placeActionRequests("run-1", sub, [
      timed("between", "2026-10-01T09:00:00.0004002Z"),
    ]);

    expect(ids(placed.afterTurn.get(0))).toEqual(["between"]);
  });
});

describe("nextPendingRequest", () => {
  const at = (id: string, minute: number, state: AiRequest["state"] = "pending"): AiRequest => ({
    ...makeRequest({ id }),
    createdAt: `2026-01-01T10:0${minute}:00Z`,
    state,
  });
  const requests = [at("c", 3), at("b", 2), at("a", 1), at("done", 0, "approved")];

  test("the oldest pending one first, then each newer one, starting over after the last", () => {
    expect(nextPendingRequest(requests, null)?.id).toBe("a");
    expect(nextPendingRequest(requests, requests[2])?.id).toBe("b");
    expect(nextPendingRequest(requests, requests[1])?.id).toBe("c");
    expect(nextPendingRequest(requests, requests[0])?.id).toBe("a");
  });

  test("carries on from where a since decided one stood, and by id within one instant", () => {
    const decided = [at("a", 1), at("b", 2, "rejected"), at("c", 3)];
    expect(nextPendingRequest(decided, at("b", 2))?.id).toBe("c");
    expect(nextPendingRequest([at("y", 1), at("x", 1)], at("x", 1))?.id).toBe("y");
  });

  test("none when nothing is pending", () => {
    expect(nextPendingRequest([at("a", 1, "stale")], null)).toBeUndefined();
  });
});
