// What the library says when the socket under a call or a start is gone.
const CLOSED_SOCKET =
  /WebSocket is not in the OPEN state|WebSocket closed with status code|underlying connection being closed|not in the 'Connected' State/;

/** A hub failure that says nothing about the server: the back/forward cache had closed the socket. */
export class CutByCacheError extends Error {
  constructor(failure: unknown) {
    super(`The back/forward cache closed the connection: ${String(failure)}`);
  }
}

/** `error` as a `CutByCacheError` when that is all it is, given whether the page was cached. */
export function hubError(error: unknown, pageWasCached: boolean): unknown {
  return pageWasCached && CLOSED_SOCKET.test(String(error)) ? new CutByCacheError(error) : error;
}

/** Logs a failed hub call or start, unless the back/forward cache caused it. */
export function logHubError(error: unknown) {
  if (!(error instanceof CutByCacheError)) console.error(error);
}
