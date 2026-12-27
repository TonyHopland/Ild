/** One question's answer as far as it has got: what is typed, whether it is on its way, and why it was refused. */
export interface DraftReply {
  input: string;
  loading: boolean;
  error: string | null;
}

/** Text that was not delivered: its run had moved on, or another ILD had taken the item. */
export interface Undelivered {
  text: string;
  /** The other ILD, when that is why. */
  claimedBy?: string;
}

export interface MovedOnAnswer extends Undelivered {
  workItemId: string;
}

export const notDelivered = ({ claimedBy }: Undelivered) =>
  claimedBy
    ? `Not delivered: claimed by ${claimedBy}`
    : "The run moved on before your feedback was sent, so it was not delivered.";

export const IDLE_REPLY: DraftReply = { input: "", loading: false, error: null };

/**
 * The replies of a page that shows one run at a time and comes back to it, so that they outlive the view
 * they were typed in. Each is kept for its question: the run and the visit it waits at. Text whose question
 * is no longer asked is moved to the answers that were not delivered.
 */
export class AnswerDrafts {
  private readonly visits = new Map<string, string>();
  private readonly workItems = new Map<string, string>();
  /** The runs the last list read found waiting; null before the first. */
  private waiting: ReadonlySet<string> | null = null;
  /** The work items another ILD holds, with its name. */
  private taken: ReadonlyMap<string, string> = new Map();
  private readonly replies = new Map<string, DraftReply>();
  private readonly listeners = new Set<() => void>();
  private undelivered: readonly MovedOnAnswer[] = [];
  private changes = 0;

  subscribe = (listener: () => void): (() => void) => {
    this.listeners.add(listener);
    return () => {
      this.listeners.delete(listener);
    };
  };

  /** Moves with every change, for views to render by. */
  version = (): number => this.changes;

  movedOn = (): readonly MovedOnAnswer[] => this.undelivered;

  /** The run has been read to wait at this visit; an empty one when it asks nothing. */
  waitsAt(runId: string, visitId: string, workItemId: string): void {
    this.workItems.set(runId, workItemId);
    if (this.visits.get(runId) === visitId) return;
    this.visits.set(runId, visitId);
    for (const question of this.replies.keys()) this.report(question);
    this.changed();
  }

  /** The list has been read: these are the runs that still wait for a person, and the items other ILDs hold. */
  keepWaiting(runIds: Iterable<string>, taken: ReadonlyMap<string, string> = new Map()): void {
    this.waiting = new Set(runIds);
    this.taken = taken;
    const moved = [...this.replies.keys()].filter((question) => this.report(question));
    if (moved.length > 0) this.changed();
  }

  /** Names the question the run waits at now, to settle it even if the run has moved on by then. */
  questionOf(runId: string): string {
    return `${runId}|${this.visits.get(runId) ?? ""}`;
  }

  read(runId: string): DraftReply {
    return this.replies.get(this.questionOf(runId)) ?? IDLE_REPLY;
  }

  update(question: string, change: Partial<DraftReply>): void {
    this.replies.set(question, { ...(this.replies.get(question) ?? IDLE_REPLY), ...change });
    // An answer on its way is not reported until it is known whether it got there.
    if (change.loading === false) this.report(question);
    this.changed();
  }

  addMovedOn(answer: MovedOnAnswer): void {
    this.undelivered = [...this.undelivered, answer];
    this.changed();
  }

  dismissMovedOn(answer: MovedOnAnswer): void {
    this.undelivered = this.undelivered.filter((a) => a !== answer);
    this.changed();
  }

  /** Moves a question's text to the undelivered answers if the question is no longer asked. */
  private report(question: string): boolean {
    const runId = question.slice(0, question.indexOf("|"));
    const reply = this.replies.get(question);
    const workItemId = this.workItems.get(runId);
    if (!reply?.input || reply.loading || !workItemId) return false;
    if (question === this.questionOf(runId) && (this.waiting?.has(runId) ?? true)) return false;
    this.replies.delete(question);
    const claimedBy = this.taken.get(workItemId);
    this.undelivered = [
      ...this.undelivered,
      { workItemId, text: reply.input, ...(claimedBy && { claimedBy }) },
    ];
    return true;
  }

  private changed(): void {
    this.changes++;
    for (const listener of Array.from(this.listeners)) listener();
  }
}
