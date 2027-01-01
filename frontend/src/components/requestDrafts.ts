import type { OpenPrEdit } from "../types";

/** What a person has made of one request without deciding it yet. */
export interface RequestDraft {
  /** The title and description of a pull request being edited; null while it is as asked. */
  edit: OpenPrEdit | null;
  /** The reason for rejecting, as far as it is typed. */
  reason: string;
  /** Whether Reject is waiting to be confirmed. */
  rejectOpen: boolean;
  /** Why the last decision was refused. */
  refusal: string | null;
}

const UNTOUCHED: RequestDraft = { edit: null, reason: "", rejectOpen: false, refusal: null };

/**
 * The drafts of a page that shows one request at a time and comes back to it, so that they outlive the card
 * they were typed in. Each is kept for its request.
 */
export class RequestDrafts {
  private readonly drafts = new Map<string, RequestDraft>();
  private readonly listeners = new Set<() => void>();
  /** Requests whose draft outlives their absence from the list; true once only their return is awaited. */
  private readonly held = new Map<string, boolean>();

  subscribe = (listener: () => void): (() => void) => {
    this.listeners.add(listener);
    return () => {
      this.listeners.delete(listener);
    };
  };

  /** The same object until the draft changes, for views to render by. */
  read(requestId: string): RequestDraft {
    return this.drafts.get(requestId) ?? UNTOUCHED;
  }

  update(requestId: string, change: Partial<RequestDraft>): void {
    this.drafts.set(requestId, { ...this.read(requestId), ...change });
    this.changed();
  }

  /**
   * A rejection is on its way. The request reads as rejected while it is delivered, and comes back if that
   * fails, so a list read meanwhile must not take the typed reason with it.
   */
  hold(requestId: string): void {
    this.held.set(requestId, false);
  }

  /** The rejection was answered; `mayReturn` when the request may still be pending. */
  settle(requestId: string, mayReturn: boolean): void {
    if (!this.held.has(requestId)) return;
    if (mayReturn) this.held.set(requestId, true);
    else this.held.delete(requestId);
  }

  /** Drops the drafts of every other request, except those held. */
  keepOnly(requestIds: ReadonlySet<string>): void {
    for (const [id, returning] of this.held)
      if (returning && requestIds.has(id)) this.held.delete(id);
    const gone = [...this.drafts.keys()].filter((id) => !requestIds.has(id) && !this.held.has(id));
    if (gone.length === 0) return;
    for (const id of gone) this.drafts.delete(id);
    this.changed();
  }

  private changed(): void {
    for (const listener of Array.from(this.listeners)) listener();
  }
}
