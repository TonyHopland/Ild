import type { AiRequest, WorkItem } from "../types";
import {
  countNeedsYou,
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
  /** The page's list: null until a full read, and while only the short form has been read or failed; "failed" when a full read failed. */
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
 * the number alone needs. Only the latest read counts, except that a request decided in this window stays gone from
 * every read until the server stops returning it. A read that fails shows no number rather than an old one.
 */
export class NeedsYouStore {
  private result: NeedsYouRead | "failed" | null = null;
  private snapshot: NeedsYouSnapshot = NOTHING;
  private readonly listeners = new Set<() => void>();
  private readonly decidedHere = new Set<string>();
  private pages = 0;
  private seq = 0;
  private timer: ReturnType<typeof setTimeout> | null = null;
  private waitingSince = 0;
  private readonly waiting: ((landed: boolean) => void)[] = [];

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
    this.timer = setTimeout(() => void this.refreshNow(), Math.max(0, wait));
  }

  /**
   * Reads now, in place of any read waiting or in flight. Resolves once the latest read has landed, which is a later
   * one if this one is replaced: true when it was shown, false when it failed.
   */
  refreshNow(): Promise<boolean> {
    this.cancelWaiting();
    const seq = ++this.seq;
    const full = this.pages > 0;
    const landed = new Promise<boolean>((resolve) => this.waiting.push(resolve));
    void (async () => {
      let next: NeedsYouRead | "failed";
      try {
        next = this.withoutDecided(await this.read(full));
      } catch (err) {
        console.error(err);
        next = "failed";
      }
      if (seq !== this.seq) return;
      this.set(next, full);
      this.settle(next !== "failed");
    })();
    return landed;
  }

  /** A person is on the Needs you page, which lists everything; returns how to say they left. */
  watchPage(): () => void {
    this.pages++;
    if (this.result === null || this.result === "failed" || this.result.form !== "full")
      void this.refreshNow();
    let watching = true;
    return () => {
      if (!watching) return;
      watching = false;
      this.pages--;
    };
  }

  /** This window decided the request: it is gone from what shows at once, and the server's event reads again. */
  decided(requestId: string): void {
    this.decidedHere.add(requestId);
    const current = this.result;
    if (current === null || current === "failed") return;
    if (!current.requests.some((r) => r.id === requestId)) return;
    this.set(this.withoutDecided(current), true);
  }

  /**
   * What was read, less the requests decided in this window: a read that began before the decision can land after it,
   * and must not bring the request back. An id the server no longer returns is forgotten.
   */
  private withoutDecided(read: NeedsYouRead): NeedsYouRead {
    if (this.decidedHere.size === 0) return read;
    const returned = new Set(read.requests.map((r) => r.id));
    for (const id of Array.from(this.decidedHere))
      if (!returned.has(id)) this.decidedHere.delete(id);
    return {
      ...read,
      requests: read.requests.filter((r) => !this.decidedHere.has(r.id)),
    } as NeedsYouRead;
  }

  /** Nothing is read or shown after this, until the store is asked again. */
  dispose(): void {
    this.cancelWaiting();
    this.seq++;
    this.settle(false);
  }

  private settle(landed: boolean) {
    for (const resolve of this.waiting.splice(0)) resolve(landed);
  }

  private cancelWaiting() {
    if (this.timer !== null) clearTimeout(this.timer);
    this.timer = null;
  }

  /** `full` is whether the page's list was asked for; a failure shows its error only there. */
  private set(result: NeedsYouRead | "failed", full: boolean) {
    this.result = result;
    this.snapshot =
      result === "failed"
        ? full
          ? FAILED
          : NOTHING
        : result.form === "full"
          ? this.fullSnapshot(result)
          : {
              entries: null,
              count: countNeedsYou(needsYouEntries(result.requests, result.parked)),
            };
    for (const listener of Array.from(this.listeners)) listener();
  }

  private fullSnapshot(result: Extract<NeedsYouRead, { form: "full" }>): NeedsYouSnapshot {
    const entries = needsYouEntries(result.requests, result.parked);
    return { entries, count: countNeedsYou(entries) };
  }
}
