/**
 * Tells whoever listens that this window decided a request, so what shows pending (the Needs you list and its
 * number) can drop it at once instead of when the server's next event and read arrive.
 */
const listeners = new Set<(requestId: string) => void>();

export function onRequestDecided(listener: (requestId: string) => void): () => void {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}

export function announceRequestDecided(requestId: string): void {
  for (const listener of Array.from(listeners)) listener(requestId);
}
