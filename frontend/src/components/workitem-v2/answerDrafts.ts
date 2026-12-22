/** One question's answer as far as it has got: what is typed, whether it is on its way, and why it was refused. */
export interface DraftReply {
  input: string;
  loading: boolean;
  error: string | null;
}

/** An answer that was not delivered because its run had moved on. */
export interface MovedOnAnswer {
  workItemId: string;
  text: string;
}

export const IDLE_REPLY: DraftReply = { input: "", loading: false, error: null };

/**
 * The replies of a page that shows one run at a time and comes back to it, so that they outlive the view
 * they were typed in. Each is kept for its question: the run and the visit it waits at.
 */
export class AnswerDrafts {
  private readonly visits = new Map<string, string>();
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

  /** The run has been read to wait at this visit. */
  waitsAt(runId: string, visitId: string): void {
    this.visits.set(runId, visitId);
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

  private changed(): void {
    this.changes++;
    for (const listener of Array.from(this.listeners)) listener();
  }
}
