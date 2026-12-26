import type { ClaimHolder, ClaimLapse, WorkItemClaim } from "../types";

const at = (minutes: number) => new Date(Date.now() + minutes * 60_000).toISOString();

export const heldBy = (name: string, holder: Partial<ClaimHolder> = {}): WorkItemClaim => ({
  holder: { name, url: null, lastSeenAt: at(-2), expiresAt: at(13.5), ...holder },
  isMine: false,
  lapsed: null,
});

export const lapsedFrom = (name: string, lapse: Partial<ClaimLapse> = {}): WorkItemClaim => ({
  holder: null,
  isMine: false,
  lapsed: { name, wasMine: false, at: at(-3), ...lapse },
});
