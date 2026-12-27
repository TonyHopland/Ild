import { useSyncExternalStore } from "react";
import type { ChatSettingsChange } from "./auth";
import type { ChatListedItem } from "../types";
import { mergedListChange, withSaveError, type SaveErrors } from "../utils/actorPermissions";

/**
 * The settings writes of every chat, kept for the whole page rather than by the view that started them:
 * the Chat tab mounts a view per chat, so a save made in one chat may end while another is shown, and a
 * view opened on the chat again must still see its waiting change, its held choices and its errors.
 * Shared by the bubble and the Chat tab.
 */

/** A permission choice not yet read back, and the write that carries it. */
export interface HeldChoice {
  value: string;
  carrier: number;
}

/** A write waiting for the chat's one in flight: a settings change, or a follow or unfollow. */
interface QueuedWrite {
  change: ChatSettingsChange;
  /** Names the permission choices a settings change holds. */
  carrier?: number;
  /** A follow or unfollow; a settings change is sent with the io's update. */
  write?: () => Promise<void>;
  // The switches of the writes that failed while it waited: its own failure is told after theirs.
  failedAhead?: Set<string>;
  // A "settings" choice joined it since, so saving it clears that message after all.
  choseSince?: boolean;
}

export interface ChatSettingsWrites {
  // Why a settings change failed, kept per switch (a permission key, or "settings" for the repositories permission, lists
  // and follows) until the person has dismissed it or that same switch is saved: a later save of another switch does not
  // clear it, and neither does a "settings" write that was already waiting when a "settings" write failed.
  errors: Readonly<Record<string, SaveErrors>>;
  // Permission choices made and not yet read back or failed, shown as made so the panel never shows the old value while a save runs.
  // Each is held by the write that carries it, and only the end of that write lets it go.
  chosen: Readonly<Record<string, Readonly<Record<string, HeldChoice>>>>;
  // The chats with a write in flight. What is chosen meanwhile waits and is sent, one write at a time and in the
  // order chosen, once that chat's write has been read back. `waiting` is the settings changes still to be sent.
  busy: ReadonlySet<string>;
  waiting: Readonly<Record<string, ChatSettingsChange>>;
}

/** How a write reaches the server, and what is read again once it has ended. */
export interface ChatSettingsIo {
  update: (id: string, change: ChatSettingsChange) => Promise<void>;
  refreshHistory: () => Promise<unknown>;
}

const initial: ChatSettingsWrites = { errors: {}, chosen: {}, busy: new Set(), waiting: {} };
let state = initial;
let carriers = 0;
// Bumped when the person signs out, so a write still under way then changes nothing the next person sees or sends.
let session = 0;
// How many of each chat's writes have ended, so an open that overlapped one knows its answer may predate it.
const ended = new Map<string, number>();
const queued = new Map<string, QueuedWrite[]>();
const waitingItems = new Map<string, ChatListedItem>();
const listeners = new Set<() => void>();
const readers = new Set<(id: string) => Promise<void>>();

function update(next: (s: ChatSettingsWrites) => Partial<ChatSettingsWrites>) {
  state = { ...state, ...next(state) };
  for (const listener of listeners) listener();
}

function subscribe(listener: () => void) {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}

export function useChatSettingsWrites(): ChatSettingsWrites {
  return useSyncExternalStore(subscribe, () => state);
}

/** Reads a chat's settings back after each of its writes, for as long as the caller is mounted. Returns the unsubscribe. */
export function onChatSettingsWritten(read: (id: string) => Promise<void>): () => void {
  readers.add(read);
  return () => {
    readers.delete(read);
  };
}

export function endedChatSettingsWrites(id: string): number {
  return ended.get(id) ?? 0;
}

/** What was known of a work item when it was picked, shown while its addition waits. */
export function rememberWaitingItem(item: ChatListedItem) {
  waitingItems.set(item.workItemId, item);
}

export function waitingItem(id: string): ChatListedItem | undefined {
  return waitingItems.get(id);
}

export function dismissChatSettingsErrors(id: string) {
  update(({ errors }) => {
    const next = { ...errors };
    delete next[id];
    return { errors: next };
  });
}

/**
 * Forgets every chat's writes: their waiting changes, held choices and errors. Called when the person signs out, so
 * nothing of theirs is shown to, or sent as, whoever signs in next.
 */
export function resetChatSettingsWrites() {
  session++;
  state = initial;
  carriers = 0;
  ended.clear();
  queued.clear();
  waitingItems.clear();
  for (const listener of listeners) listener();
}

/** The switches a settings change touches: each permission it names, and "settings" for the repositories permission and lists. */
function keysOf(change: ChatSettingsChange): string[] {
  const keys = Object.keys(change.permissions ?? {});
  if (change.overrideWorkItemPermissions !== undefined) keys.push("overrideWorkItemPermissions");
  // Repositories, lists, and a follow or unfollow (which carries no change) share one key.
  if (
    keys.length === 0 ||
    change.repositories !== undefined ||
    change.addWorkItemIds ||
    change.removeWorkItemIds
  )
    keys.push("settings");
  return keys;
}

function without(errors: SaveErrors, keys: string[]) {
  const next = { ...errors };
  for (const key of keys) delete next[key];
  return next;
}

// A permission choice shows as made from here until the write that carries it has been read back or has failed.
function holdChoices(id: string, change: ChatSettingsChange, carrier: number) {
  if (!change.permissions) return;
  const choices = Object.entries(change.permissions).map(([key, value]) => [
    key,
    { value, carrier },
  ]);
  update(({ chosen }) => ({
    chosen: { ...chosen, [id]: { ...chosen[id], ...Object.fromEntries(choices) } },
  }));
}

function releaseChoices(id: string, carrier: number) {
  update(({ chosen }) => {
    const held = chosen[id];
    if (!held) return {};
    const left = Object.fromEntries(
      Object.entries(held).filter(([, choice]) => choice.carrier !== carrier),
    );
    const next = { ...chosen };
    if (Object.keys(left).length > 0) next[id] = left;
    else delete next[id];
    return { chosen: next };
  });
}

/** Two settings changes made one after the other as one: the later choice wins, an id added then removed is not sent. */
function mergedSettings(first: ChatSettingsChange, next: ChatSettingsChange): ChatSettingsChange {
  const list = mergedListChange(
    { add: first.addWorkItemIds ?? [], remove: first.removeWorkItemIds ?? [] },
    { add: next.addWorkItemIds ?? [], remove: next.removeWorkItemIds ?? [] },
  );
  const merged: ChatSettingsChange = { ...first, ...next };
  if (first.permissions || next.permissions)
    merged.permissions = { ...first.permissions, ...next.permissions };
  if (list.add.length > 0) merged.addWorkItemIds = list.add;
  else delete merged.addWorkItemIds;
  if (list.remove.length > 0) merged.removeWorkItemIds = list.remove;
  else delete merged.removeWorkItemIds;
  return merged;
}

function showWaiting(id: string) {
  const changes = (queued.get(id) ?? []).filter((w) => !w.write).map((w) => w.change);
  update((s) => {
    const next = { ...s.waiting };
    if (changes.length > 0) next[id] = changes.reduce(mergedSettings, {});
    else delete next[id];
    return { waiting: next };
  });
}

/** Adds the change to the chat's last waiting write if that is a settings change, and returns the carrier it is written with. */
function queueSettings(id: string, change: ChatSettingsChange) {
  const queue = queued.get(id) ?? [];
  let last = queue[queue.length - 1];
  if (!last || last.write) {
    last = { carrier: ++carriers, change: {} };
    queue.push(last);
    queued.set(id, queue);
  }
  last.change = mergedSettings(last.change, change);
  // A choice made after the failure clears its message when saved.
  if (keysOf(change).includes("settings")) last.choseSince = true;
  showWaiting(id);
  return last.carrier!;
}

function takeQueued(id: string) {
  const queue = queued.get(id);
  const first = queue?.shift();
  if (queue?.length === 0) queued.delete(id);
  if (first) showWaiting(id);
  return first;
}

export function changeChatSettings(id: string, change: ChatSettingsChange, io: ChatSettingsIo) {
  if (state.busy.has(id)) {
    holdChoices(id, change, queueSettings(id, change));
    return Promise.resolve();
  }
  const carrier = ++carriers;
  holdChoices(id, change, carrier);
  return runWrite(id, { change, carrier }, io);
}

/** A follow or unfollow: a write that is no settings change, run in turn with them. */
export function writeChatSettings(id: string, write: () => Promise<void>, io: ChatSettingsIo) {
  const entry: QueuedWrite = { change: {}, write };
  if (state.busy.has(id)) {
    queued.set(id, [...(queued.get(id) ?? []), entry]);
    return Promise.resolve();
  }
  return runWrite(id, entry, io);
}

async function runWrite(id: string, entry: QueuedWrite, io: ChatSettingsIo): Promise<void> {
  const { change, carrier } = entry;
  // The chat stays busy until the change has been read back, and what is chosen meanwhile waits,
  // so two quick changes are not each built from the same stale settings.
  const started = session;
  const current = () => started === session;
  update(({ busy }) => ({ busy: new Set(busy).add(id) }));
  try {
    try {
      await (entry.write ? entry.write() : io.update(id, change));
      // Saved: the errors of the switches this write carried are out of date; the others stay until dismissed.
      const keepsSettings = entry.failedAhead?.has("settings") && !entry.choseSince;
      const saved = keysOf(change).filter((key) => !(keepsSettings && key === "settings"));
      if (current())
        update(({ errors }) =>
          errors[id] ? { errors: { ...errors, [id]: without(errors[id], saved) } } : {},
        );
    } catch (e) {
      const message =
        (e as { message?: string })?.message ?? "Could not change the chat's settings.";
      if (current()) {
        const keys = keysOf(change);
        for (const waiting of queued.get(id) ?? []) {
          waiting.failedAhead = new Set([...(waiting.failedAhead ?? []), ...keys]);
          if (keys.includes("settings")) waiting.choseSince = false;
        }
        update(({ errors }) => ({
          errors: {
            ...errors,
            [id]: withSaveError(errors[id] ?? {}, keys, message, entry.failedAhead ?? new Set()),
          },
        }));
      }
    }
    if (!current()) return;
    await Promise.all(
      [...readers].map((read) => read(id).catch((err: unknown) => console.error(err))),
    );
    void io.refreshHistory().catch((err: unknown) => console.error(err));
  } finally {
    if (current()) {
      // Read back or failed: the choices this write carried stop being held, so the panel shows what the chat holds.
      if (carrier !== undefined) releaseChoices(id, carrier);
      ended.set(id, (ended.get(id) ?? 0) + 1);
      update(({ busy }) => {
        const next = new Set(busy);
        next.delete(id);
        return { busy: next };
      });
    }
  }
  if (!current()) return;
  const next = takeQueued(id);
  if (next) await runWrite(id, next, io);
}
