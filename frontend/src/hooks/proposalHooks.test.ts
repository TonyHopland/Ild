// @vitest-environment jsdom
import { afterEach, describe, expect, test, vi, type MockInstance } from "vite-plus/test";
import { renderHook, act, waitFor } from "@testing-library/react";
import { usePendingLoopTemplateProposalCounts } from "./usePendingLoopTemplateProposalCounts";
import * as signalRHook from "./useSignalR";
import { WorkItemHubProvider } from "./useWorkItemHub";
import { useRequests } from "./useRequests";
import { loopTemplateProposalService } from "../services/auth";
import { requestService } from "../services/requests";
import { deferred, fakeHub, routeHubs, type Deferred } from "../test-support";
import { makeRequest } from "../test-support.requests";
import type { AiRequest } from "../types";

// The request list hook and the pending-count hook of loop template proposals keep one set of rules: join
// the hub group before every snapshot read, on connect and reconnect; re-read
// on a hint for the target; never show a late answer for an older read or an
// earlier target; for counts, the latest read wins and a failed one shows none.

/** Reads the test answers one by one, in any order. */
function heldReads<T>() {
  const reads: Deferred<T>[] = [];
  const read = () => {
    const next = deferred<T>();
    reads.push(next);
    return next.promise;
  };
  return { reads, read };
}

type Target = { workItemId: string } | { chatSessionId: string };
type RequestPayload = { requestId: string; kind: string; workItemId: string | null };

const kind = {
  use: (target: Target) => {
    const { requests, refresh } = useRequests(target);
    return { proposals: requests, refresh };
  },
  spyList: () => vi.spyOn(requestService, "list"),
  make: (id: string) => makeRequest({ id }),
  itemPayload: { requestId: "r-1", kind: "workItemEdit", workItemId: "wi-1" } as RequestPayload,
};
type Proposal = AiRequest;

const ids = (list: { id: string }[] | undefined) => list?.map((p) => p.id);

afterEach(() => {
  vi.restoreAllMocks();
});

describe("the list of requests", () => {
  test("for a work item: joins the board before every read, on connect and on reconnect, and a hint re-reads", async () => {
    const board = fakeHub("connecting");
    routeHubs(signalRHook, { "/hubs/work-item": board, "/hubs/chat": fakeHub("connected") });
    const join = deferred<void>();
    board.invoke.mockImplementation(() => join.promise);
    let onServer: Proposal[] = [kind.make("p-1")];
    const list = kind.spyList().mockImplementation(async () => onServer);

    const { result, rerender } = renderHook(() => kind.use({ workItemId: "wi-1" }), {
      wrapper: WorkItemHubProvider,
    });
    expect(list).not.toHaveBeenCalled();

    board.setState("connected");
    rerender();
    await waitFor(() => expect(board.invoke).toHaveBeenCalledWith("SubscribeToWorkItems"));
    expect(list).not.toHaveBeenCalled();
    await act(async () => join.resolve());
    await waitFor(() => expect(ids(result.current.proposals)).toEqual(["p-1"]));
    expect(list).toHaveBeenCalledWith({ workItemId: "wi-1" });

    onServer = [kind.make("p-1"), kind.make("p-2")];
    await board.emit("RequestCreated", kind.itemPayload);
    await waitFor(() => expect(ids(result.current.proposals)).toEqual(["p-1", "p-2"]));

    const rejoin = deferred<void>();
    board.invoke.mockImplementation(() => rejoin.promise);
    board.invoke.mockClear();
    const readsBefore = list.mock.calls.length;
    board.setState("reconnecting");
    rerender();
    onServer = [kind.make("p-3")];
    board.setState("connected");
    rerender();
    await waitFor(() => expect(board.invoke).toHaveBeenCalledWith("SubscribeToWorkItems"));
    expect(list).toHaveBeenCalledTimes(readsBefore);
    await act(async () => rejoin.resolve());
    await waitFor(() => expect(ids(result.current.proposals)).toEqual(["p-3"]));
  });

  test("a join that fails reads nothing", async () => {
    const board = fakeHub("connected");
    routeHubs(signalRHook, { "/hubs/work-item": board, "/hubs/chat": fakeHub("connected") });
    vi.spyOn(console, "error").mockImplementation(() => {});
    board.invoke.mockImplementation(() => Promise.reject(new Error("join refused")));
    const list = kind.spyList().mockResolvedValue([]);

    const { result } = renderHook(() => kind.use({ workItemId: "wi-1" }), {
      wrapper: WorkItemHubProvider,
    });

    await waitFor(() => expect(board.invoke).toHaveBeenCalledWith("SubscribeToWorkItems"));
    await act(async () => {});
    expect(list).not.toHaveBeenCalled();
    expect(result.current.proposals).toBeUndefined();
  });

  test("for a chat: reads by its id once the board is joined, joins no chat group, and re-reads on a request decision", async () => {
    const board = fakeHub("connected");
    const chatHub = fakeHub("connected");
    routeHubs(signalRHook, { "/hubs/work-item": board, "/hubs/chat": chatHub });
    const join = deferred<void>();
    board.invoke.mockImplementation(() => join.promise);
    let onServer: Proposal[] = [kind.make("p-1")];
    const list = kind.spyList().mockImplementation(async () => onServer);

    const { result } = renderHook(() => kind.use({ chatSessionId: "chat-1" }), {
      wrapper: WorkItemHubProvider,
    });
    await waitFor(() => expect(board.invoke).toHaveBeenCalledWith("SubscribeToWorkItems"));
    expect(list).not.toHaveBeenCalled();
    await act(async () => join.resolve());
    await waitFor(() => expect(ids(result.current.proposals)).toEqual(["p-1"]));
    expect(list).toHaveBeenCalledWith({ chatSessionId: "chat-1" });
    expect(chatHub.invoke).not.toHaveBeenCalledWith("SubscribeToChat", expect.anything());

    onServer = [kind.make("p-1"), kind.make("p-2")];
    await board.emit("RequestDecided", { ...kind.itemPayload, state: "approved" });
    await waitFor(() => expect(ids(result.current.proposals)).toEqual(["p-1", "p-2"]));
  });

  test("a late answer to an older read never replaces a newer one", async () => {
    const board = fakeHub("connected");
    routeHubs(signalRHook, { "/hubs/work-item": board, "/hubs/chat": fakeHub("connected") });
    const { reads, read } = heldReads<Proposal[]>();
    kind.spyList().mockImplementation(read);

    const { result } = renderHook(() => kind.use({ workItemId: "wi-1" }), {
      wrapper: WorkItemHubProvider,
    });
    await waitFor(() => expect(reads.length).toBe(1));
    await board.emit("RequestCreated", kind.itemPayload);
    await waitFor(() => expect(reads.length).toBe(2));

    await act(async () => reads[1].resolve([kind.make("p-new")]));
    await waitFor(() => expect(ids(result.current.proposals)).toEqual(["p-new"]));
    await act(async () => reads[0].resolve([kind.make("p-old")]));
    expect(ids(result.current.proposals)).toEqual(["p-new"]);
  });

  test("a late answer for the previous target is never shown for the next", async () => {
    routeHubs(signalRHook, {
      "/hubs/work-item": fakeHub("connected"),
      "/hubs/chat": fakeHub("connected"),
    });
    const forFirst = deferred<Proposal[]>();
    kind
      .spyList()
      .mockImplementation(async (filter: { workItemId?: string }) =>
        filter.workItemId === "wi-1" ? forFirst.promise : [kind.make("p-2")],
      );

    const { result, rerender } = renderHook(
      ({ workItemId }: { workItemId: string }) => kind.use({ workItemId }),
      { initialProps: { workItemId: "wi-1" }, wrapper: WorkItemHubProvider },
    );
    rerender({ workItemId: "wi-2" });
    await waitFor(() => expect(ids(result.current.proposals)).toEqual(["p-2"]));

    await act(async () => forFirst.resolve([kind.make("p-1")]));
    expect(ids(result.current.proposals)).toEqual(["p-2"]);
  });
});

type Count = number | Record<string, number>;

interface CountKind<T extends Count> {
  name: string;
  use: () => T;
  spyRead: () => MockInstance<() => Promise<T>>;
  hintPayload: RequestPayload;
  some: T;
  more: T;
  none: T;
}

const loopTemplateCounts: CountKind<Record<string, number>> = {
  name: "loop template proposals",
  use: () => usePendingLoopTemplateProposalCounts(),
  spyRead: () => vi.spyOn(loopTemplateProposalService, "pendingCounts"),
  hintPayload: { requestId: "r-1", kind: "loopTemplate", workItemId: null },
  some: { "tpl-1": 2 },
  more: { "tpl-1": 5, "tpl-2": 1 },
  none: {},
};

function describePendingCount<T extends Count>(kind: CountKind<T>) {
  describe(`the pending count of ${kind.name}`, () => {
    test("joins the board before every read, on connect and on reconnect, and a hint re-reads", async () => {
      const board = fakeHub("connected");
      routeHubs(signalRHook, { "/hubs/work-item": board });
      const join = deferred<void>();
      board.invoke.mockImplementation(() => join.promise);
      let onServer = kind.some;
      const read = kind.spyRead().mockImplementation(async () => onServer);

      const { result, rerender } = renderHook(() => kind.use(), { wrapper: WorkItemHubProvider });
      expect(result.current).toEqual(kind.none);
      await waitFor(() => expect(board.invoke).toHaveBeenCalledWith("SubscribeToWorkItems"));
      expect(read).not.toHaveBeenCalled();
      await act(async () => join.resolve());
      await waitFor(() => expect(result.current).toEqual(kind.some));

      onServer = kind.more;
      await board.emit("RequestCreated", kind.hintPayload);
      await waitFor(() => expect(result.current).toEqual(kind.more));

      const rejoin = deferred<void>();
      board.invoke.mockImplementation(() => rejoin.promise);
      board.invoke.mockClear();
      const readsBefore = read.mock.calls.length;
      board.setState("reconnecting");
      rerender();
      onServer = kind.some;
      board.setState("connected");
      rerender();
      await waitFor(() => expect(board.invoke).toHaveBeenCalledWith("SubscribeToWorkItems"));
      expect(read).toHaveBeenCalledTimes(readsBefore);
      await act(async () => rejoin.resolve());
      await waitFor(() => expect(result.current).toEqual(kind.some));
    });

    test("only the latest read counts, and a failed one shows none rather than an old count", async () => {
      const board = fakeHub("connected");
      routeHubs(signalRHook, { "/hubs/work-item": board });
      vi.spyOn(console, "error").mockImplementation(() => {});
      const { reads, read } = heldReads<T>();
      kind.spyRead().mockImplementation(read);

      const { result } = renderHook(() => kind.use(), { wrapper: WorkItemHubProvider });
      await waitFor(() => expect(reads.length).toBe(1));
      await act(async () => reads[0].resolve(kind.some));
      await waitFor(() => expect(result.current).toEqual(kind.some));

      await board.emit("RequestCreated", kind.hintPayload);
      await board.emit("RequestCreated", kind.hintPayload);
      await waitFor(() => expect(reads.length).toBe(3));
      await act(async () => reads[2].resolve(kind.more));
      await waitFor(() => expect(result.current).toEqual(kind.more));
      await act(async () => reads[1].resolve(kind.some));
      expect(result.current).toEqual(kind.more);

      await board.emit("RequestCreated", kind.hintPayload);
      await waitFor(() => expect(reads.length).toBe(4));
      await act(async () => reads[3].reject(new Error("read failed")));
      await waitFor(() => expect(result.current).toEqual(kind.none));
    });
  });
}

describePendingCount(loopTemplateCounts);

describe("the pending loop template proposal counts", () => {
  test("listen on the provider's hub, asking for no connection of their own, and re-read on its hints", async () => {
    const shared = fakeHub("connected");
    const asked = routeHubs(signalRHook, { "/hubs/work-item": shared });
    let onServer: Record<string, number> = { "tpl-1": 1 };
    vi.spyOn(loopTemplateProposalService, "pendingCounts").mockImplementation(async () => onServer);

    const { result } = renderHook(() => usePendingLoopTemplateProposalCounts(), {
      wrapper: WorkItemHubProvider,
    });
    await waitFor(() => expect(result.current).toEqual({ "tpl-1": 1 }));
    expect(shared.invoke).toHaveBeenCalledWith("SubscribeToWorkItems");
    expect(asked.filter((url) => url !== null)).toEqual(["/hubs/work-item"]);

    onServer = { "tpl-1": 3 };
    await shared.emit("RequestDecided", {
      requestId: "r-1",
      kind: "loopTemplate",
      workItemId: null,
      state: "approved",
    });
    await waitFor(() => expect(result.current).toEqual({ "tpl-1": 3 }));
  });
});
