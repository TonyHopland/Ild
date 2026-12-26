import type { MissingDetails } from "../types";

export const missingDetails = (overrides: Partial<MissingDetails> = {}): MissingDetails => ({
  total: 0,
  repositories: [],
  loops: [],
  agents: [],
  duplicates: [],
  unmapped: { total: 0, items: [] },
  withoutLoop: { total: 0, items: [] },
  ...overrides,
});
