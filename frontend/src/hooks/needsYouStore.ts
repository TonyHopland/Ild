import type { AiRequest, WorkItem } from "../types";
import {
  needsYouEntries,
  type NeedsYouEntry,
  type NeedsYouParked,
  type NeedsYouRequest,
} from "../utils/needsYou";

/** How long the board must be quiet before what waits for a person is read. */
export const NEEDS_YOU_QUIET_MS = 300;
/** The longest a read is put off by events that keep arriving, so a steady stream still updates the number. */
export const NEEDS_YOU_MAX_WAIT_MS = 2000;

/** What one read of the server gave: everything the page lists, or only what the number needs. */
export type NeedsYouRead =
  | { form: "full"; requests: AiRequest[]; parked: WorkItem[] }
  | { form: "brief"; requests: NeedsYouRequest[]; parked: NeedsYouParked[] };

/** What the list holds once read; "failed" when the server could not be read, null until it answers. */
export type NeedsYou = NeedsYouEntry[] | "failed" | null;

export interface NeedsYouSnapshot {
  /** The page's list: null until a full read, and while only the short form has been read. */
  entries: NeedsYou;
  /** The one number the header and the tab bar show; none until read, or when it cannot be. */
  count: number | null;
}

const NOTHING: NeedsYouSnapshot = { entries: null, count: null };
const FAILED: NeedsYouSnapshot = { entries: "failed", count: null };

/**
 * What waits for a person, read once for every place that shows it. Events close together give one read, after
 * `NEEDS_YOU_QUIET_MS` without another and at the latest `NEEDS_YOU_MAX_WAIT_MS` after the first. While a
 * person has the Needs you page open (`watchPage`) the read is the full list; otherwise it is the short form
 * the number alone needs. Only the latest read counts, and one that fails shows no number rather than an old one.
 */
export class NeedsYouStore {
  private result: NeedsYouRead | "failed" | null = null;
  private snapshot: NeedsYouSnapshot = NOTHING;
  private readonly listeners = new Set<() => void>();
  private pages = 0;
  private seq = 0;
  private timer: ReturnType<typeof setTimeout> | null = null;
  private waitingSince = 0;

  constructor(private readonly read: (full: boolean) => Promise<NeedsYouRead>) {}

  subscribe = (listener: () => void): (() => void) => {
    this.listeners.add(listener);
    return () => {
      this.listeners.delete(listener);
    };
  };

  getSnapshot = (): NeedsYouSnapshot => this.snapshot;

  /** An event that makes what waits for a person worth reading again. */
  request(): void {
    const now = Date.now();
    if (this.timer === null) this.waitingSince = now;
    else clearTimeout(this.timer);
    const wait = Math.min(NEEDS_YOU_QUIET_MS, this.waitingSince + NEEDS_YOU_MAX_WAIT_MS - now);
    this.timer = setTimeout(() => this.refreshNow(), Math.max(0, wait));
  }

  /** Reads now, in place of any read waiting or in flight. */
  refreshNow(): void {
    this.cancelWaiting();
    const seq = ++this.seq;
    void (async () => {
      let next: NeedsYouRead | "failed";
      try {
        next = await this.read(this.pages > 0);
      } catch (err) {
        console.error(err);
        next = "failed";
      }
      if (seq === this.seq) this.set(next);
    })();
  }

  /** A person is on the Needs you page, which lists everything; returns how to say they left. */
  watchPage(): () => void {
    this.pages++;
    if (this.result === null || this.result === "failed" || this.result.form !== "full")
      this.refreshNow();
    let watching = true;
    return () => {
      if (!watching) return;
      watching = false;
      this.pages--;
    };
  }

  /** This window decided the request: it is gone from what shows at once, and the server's event reads again. */
  decided(requestId: string): void {
    const current = this.result;
    if (current === null || current === "failed") return;
    if (!current.requests.some((r) => r.id === requestId)) return;
    this.set({
      ...current,
      requests: current.requests.filter((r) => r.id !== requestId),
    } as NeedsYouRead);
  }

  /** Nothing is read or shown after this, until the store is asked again. */
  dispose(): void {
    this.cancelWaiting();
    this.seq++;
  }

  private cancelWaiting() {
    if (this.timer !== null) clearTimeout(this.timer);
    this.timer = null;
  }

  private set(result: NeedsYouRead | "failed") {
    this.result = result;
    this.snapshot =
      result === "failed"
        ? FAILED
        : result.form === "full"
          ? this.fullSnapshot(result)
          : { entries: null, count: needsYouEntries(result.requests, result.parked).length };
    for (const listener of Array.from(this.listeners)) listener();
  }

  private fullSnapshot(result: Extract<NeedsYouRead, { form: "full" }>): NeedsYouSnapshot {
    const entries = needsYouEntries(result.requests, result.parked);
    return { entries, count: entries.length };
  }
}
