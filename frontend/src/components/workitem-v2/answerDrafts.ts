/**
 * Answers typed and not yet sent, each kept for the question it was typed under: the run and the
 * visit it waits at. Held by a page that shows one run at a time and comes back to it.
 */
export class AnswerDrafts {
  private readonly visits = new Map<string, string>();
  private readonly texts = new Map<string, string>();

  private key(runId: string): string {
    return `${runId}|${this.visits.get(runId) ?? ""}`;
  }

  /** The run has been read to wait at this visit. What was typed before that was typed for it. */
  waitsAt(runId: string, visitId: string): void {
    const unread = this.visits.has(runId) ? undefined : this.texts.get(`${runId}|`);
    this.visits.set(runId, visitId);
    if (unread === undefined) return;
    this.texts.delete(`${runId}|`);
    this.texts.set(this.key(runId), unread);
  }

  read(runId: string): string {
    return this.texts.get(this.key(runId)) ?? "";
  }

  write(runId: string, text: string): void {
    this.texts.set(this.key(runId), text);
  }

  /** Drops the draft of the question the run waits at now, even if it has moved on by the time of the call. */
  dropper(runId: string): () => void {
    const key = this.key(runId);
    return () => {
      this.texts.delete(key);
    };
  }
}
