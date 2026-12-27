import { afterEach, beforeEach, describe, expect, test, vi } from "vite-plus/test";
import {
  NEEDS_YOU_MAX_WAIT_MS,
  NEEDS_YOU_QUIET_MS,
  NeedsYouStore,
  type NeedsYouRead,
} from "./needsYouStore";
import { needsYouEntries, type NeedsYouEntry } from "../utils/needsYou";
import { heldBy, lapsedFrom } from "../test-fixtures/claims";
import { makeRequest } from "../test-support.requests";
import { WorkItemStatus, type WorkItem } from "../types";

beforeEach(() => {
  vi.useFakeTimers();
});

afterEach(() => {
  vi.useRealTimers();
  vi.restoreAllMocks();
});

function parked(id: string, reason = "Node Failed"): WorkItem {
  return {
    id,
    title: id,
    status: WorkItemStatus.HumanFeedback,
    humanFeedbackReason: reason,
    repositoryId: "repo-1",
    createdAt: "2026-10-01T10:00:00Z",
  } as WorkItem;
}

const brief = (id: string, kind = "workItemEdit", workItemId: string | null = null) => ({
  id,
  kind,
  workItemId,
  createdAt: "2026-10-01T10:00:00Z",
});

/** A store whose reads are counted and answered with `answer`; each read says which form it was asked for. */
function storeOf(answer: (full: boolean) => NeedsYouRead | Promise<NeedsYouRead>) {
  const read = vi.fn(async (full: boolean) => answer(full));
  return { store: new NeedsYouStore(read), read };
}

describe("an item another ILD holds", () => {
  test("is listed, but neither it nor a request on it is counted; a lapsed one is", async () => {
    const held = { ...parked("held"), claim: heldBy("Gaming PC") };
    const lapsed = { ...parked("lapsed"), claim: lapsedFrom("Gaming PC") };
    const { store } = storeOf(() => ({
      form: "full",
      requests: [makeRequest({ id: "r-1", kind: "merge", workItemId: "held" })],
      parked: [held, lapsed],
    }));

    store.watchPage();
    await vi.advanceTimersByTimeAsync(0);

    const { entries, count } = store.getSnapshot();
    expect(count).toBe(1);
    expect((entries as NeedsYouEntry[]).map((e) => e.id).sort()).toEqual([
      "parked:held",
      "parked:lapsed",
    ]);
  });
});

const briefOf = (n: number): NeedsYouRead => ({
  form: "brief",
  requests: Array.from({ length: n }, (_, i) => brief(`r-${i}`)),
  parked: [],
});

describe("when what waits for a person is read", () => {
  test("events that come close together give one read, after the quiet gap", async () => {
    const { store, read } = storeOf(() => briefOf(2));

    for (let i = 0; i < 5; i++) {
      store.request();
      await vi.advanceTimersByTimeAsync(NEEDS_YOU_QUIET_MS - 50);
    }
    expect(read).not.toHaveBeenCalled();

    await vi.advanceTimersByTimeAsync(NEEDS_YOU_QUIET_MS);
    expect(read).toHaveBeenCalledTimes(1);
    expect(store.getSnapshot().count).toBe(2);
  });

  test("a steady stream of events still reads within the upper bound", async () => {
    const { store, read } = storeOf(() => briefOf(1));

    // An event every 100 ms never leaves a 300 ms gap.
    for (let elapsed = 0; elapsed < NEEDS_YOU_MAX_WAIT_MS; elapsed += 100) {
      store.request();
      await vi.advanceTimersByTimeAsync(100);
    }
    await vi.advanceTimersByTimeAsync(0);

    expect(read).toHaveBeenCalledTimes(1);
    expect(store.getSnapshot().count).toBe(1);
  });

  test("reads the short form, and the full one while the page is open", async () => {
    const { store, read } = storeOf((full) =>
      full ? { form: "full", requests: [makeRequest({ id: "a" })], parked: [] } : briefOf(1),
    );

    void store.refreshNow();
    await vi.advanceTimersByTimeAsync(0);
    expect(read).toHaveBeenLastCalledWith(false);
    expect(store.getSnapshot()).toEqual({ entries: null, count: 1 });

    const leave = store.watchPage();
    await vi.advanceTimersByTimeAsync(0);
    expect(read).toHaveBeenLastCalledWith(true);
    expect(store.getSnapshot().entries).toHaveLength(1);

    leave();
    store.request();
    await vi.advanceTimersByTimeAsync(NEEDS_YOU_QUIET_MS);
    expect(read).toHaveBeenLastCalledWith(false);
    expect(store.getSnapshot().entries).toBeNull();
  });

  test("opening the page again after a full read asks for nothing more", async () => {
    const { store, read } = storeOf(() => ({ form: "full", requests: [], parked: [] }));
    const first = store.watchPage();
    await vi.advanceTimersByTimeAsync(0);
    first();

    store.watchPage();
    await vi.advanceTimersByTimeAsync(0);

    expect(read).toHaveBeenCalledTimes(1);
  });

  test("only the latest read counts", async () => {
    const answers: ((read: NeedsYouRead) => void)[] = [];
    const { store } = storeOf(() => new Promise((resolve) => answers.push(resolve)));

    void store.refreshNow();
    void store.refreshNow();
    answers[1](briefOf(2));
    await vi.advanceTimersByTimeAsync(0);
    answers[0](briefOf(9));
    await vi.advanceTimersByTimeAsync(0);

    expect(store.getSnapshot().count).toBe(2);
  });

  test("a refresh says whether its read landed", async () => {
    let fail = false;
    const { store } = storeOf(() => {
      if (fail) throw new Error("down");
      return briefOf(1);
    });
    vi.spyOn(console, "error").mockImplementation(() => {});

    await expect(store.refreshNow()).resolves.toBe(true);
    fail = true;
    await expect(store.refreshNow()).resolves.toBe(false);
  });

  test("a replaced refresh waits for the read that replaced it", async () => {
    const answers: ((read: NeedsYouRead) => void)[] = [];
    const { store } = storeOf(() => new Promise((resolve) => answers.push(resolve)));
    const settled = vi.fn();

    void store.refreshNow().then(settled);
    void store.refreshNow();
    answers[0](briefOf(9));
    await vi.advanceTimersByTimeAsync(0);
    expect(settled).not.toHaveBeenCalled();

    answers[1](briefOf(2));
    await vi.advanceTimersByTimeAsync(0);
    expect(settled).toHaveBeenCalledWith(true);
  });

  test("disposing settles a refresh that is still waiting", async () => {
    const { store } = storeOf(() => new Promise(() => {}));
    const landed = store.refreshNow();

    store.dispose();

    await expect(landed).resolves.toBe(false);
  });

  test("a failed read shows no number instead of an old one", async () => {
    let fail = false;
    const { store } = storeOf(() => {
      if (fail) throw new Error("down");
      return briefOf(3);
    });
    vi.spyOn(console, "error").mockImplementation(() => {});
    void store.refreshNow();
    await vi.advanceTimersByTimeAsync(0);
    expect(store.getSnapshot().count).toBe(3);

    fail = true;
    void store.refreshNow();
    await vi.advanceTimersByTimeAsync(0);

    expect(store.getSnapshot()).toEqual({ entries: null, count: null });
  });

  test("a decision made here shows at once, before the next read", async () => {
    const { store } = storeOf(() => ({
      form: "full",
      requests: [makeRequest({ id: "a" }), makeRequest({ id: "b" })],
      parked: [],
    }));
    store.watchPage();
    await vi.advanceTimersByTimeAsync(0);
    expect(store.getSnapshot().count).toBe(2);

    store.decided("a");

    expect(store.getSnapshot().count).toBe(1);
    expect(store.getSnapshot().entries).toHaveLength(1);
  });

  test("a decision made here lowers the short count at once too", async () => {
    const { store } = storeOf(() => briefOf(2));
    void store.refreshNow();
    await vi.advanceTimersByTimeAsync(0);

    store.decided("r-0");

    expect(store.getSnapshot().count).toBe(1);
  });
});

describe("the number is the number of entries on the page", () => {
  const cases: { name: string; requests: ReturnType<typeof makeRequest>[]; parked: WorkItem[] }[] =
    [
      { name: "a parked item no request explains", requests: [], parked: [parked("wi-1")] },
      {
        name: "a parked item an open-pull-request request explains",
        requests: [makeRequest({ id: "pr", kind: "openPr", workItemId: "wi-1" })],
        parked: [parked("wi-1")],
      },
      {
        name: "an item waiting to be merged with its merge request",
        requests: [makeRequest({ id: "m", kind: "merge", workItemId: "wi-1" })],
        parked: [parked("wi-1", "PR Awaiting Merge")],
      },
      {
        name: "an item parked for something else, with a merge request",
        requests: [makeRequest({ id: "m", kind: "merge", workItemId: "wi-1" })],
        parked: [parked("wi-1", "Human Input Needed")],
      },
      {
        name: "requests of other kinds beside parked items",
        requests: [makeRequest({ id: "e", kind: "workItemEdit", workItemId: "wi-2" })],
        parked: [parked("wi-2"), parked("wi-3")],
      },
    ];

  test.each(cases)("$name", async ({ requests, parked: items }) => {
    const { store: full } = storeOf(() => ({ form: "full", requests, parked: items }));
    const { store: short } = storeOf(() => ({
      form: "brief",
      requests: requests.map((r) => brief(r.id, r.kind, r.workItemId)),
      parked: items.map(({ id, humanFeedbackReason, createdAt, repositoryId }) => ({
        id,
        humanFeedbackReason,
        createdAt,
        repositoryId,
      })),
    }));

    full.watchPage();
    void short.refreshNow();
    await vi.advanceTimersByTimeAsync(0);

    expect(short.getSnapshot().count).toBe(needsYouEntries(requests, items).length);
    expect(short.getSnapshot().count).toBe(full.getSnapshot().entries?.length);
    expect(short.getSnapshot().count).toBe(full.getSnapshot().count);
  });
});

describe("a decision made while a read is in flight", () => {
  test("is not undone by that read landing afterwards", async () => {
    const answers: ((read: NeedsYouRead) => void)[] = [];
    const { store } = storeOf(() => new Promise((resolve) => answers.push(resolve)));
    void store.refreshNow();

    store.decided("r-1");
    answers[0](briefOf(3));
    await vi.advanceTimersByTimeAsync(0);

    expect(store.getSnapshot().count).toBe(2);

    // Once the server stops returning it, it is forgotten.
    void store.refreshNow();
    answers[1](briefOf(1));
    await vi.advanceTimersByTimeAsync(0);
    expect(store.getSnapshot().count).toBe(1);
  });

  test("is not undone for the page's list either", async () => {
    const answers: ((read: NeedsYouRead) => void)[] = [];
    const { store } = storeOf(() => new Promise((resolve) => answers.push(resolve)));
    store.watchPage();

    store.decided("a");
    answers[0]({
      form: "full",
      requests: [makeRequest({ id: "a" }), makeRequest({ id: "b" })],
      parked: [],
    });
    await vi.advanceTimersByTimeAsync(0);

    expect(store.getSnapshot().entries).toHaveLength(1);
  });

  test("a failed short read leaves the page's list unread, and a failed full read shows its error", async () => {
    vi.spyOn(console, "error").mockImplementation(() => {});
    const { store } = storeOf(() => {
      throw new Error("down");
    });

    void store.refreshNow();
    await vi.advanceTimersByTimeAsync(0);
    expect(store.getSnapshot()).toEqual({ entries: null, count: null });

    store.watchPage();
    await vi.advanceTimersByTimeAsync(0);
    expect(store.getSnapshot()).toEqual({ entries: "failed", count: null });
  });
});
