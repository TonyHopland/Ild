import type { AiAgent } from "../types";

/**
 * Upper-cases one character at a time, as the backend's ToUpperInvariant does:
 * a letter whose upper case is several characters ("ß" → "SS") stays as it is.
 */
const normalizeTag = (tag: string) =>
  Array.from(tag.trim(), (char) => {
    const upper = char.toUpperCase();
    return Array.from(upper).length === 1 ? upper : char;
  }).join("");

/** Agent tags compare trimmed and case-insensitively, as the backend matches them. */
export function sameTag(a: string, b: string): boolean {
  return normalizeTag(a) === normalizeTag(b);
}

export interface AgentForTag {
  agent: AiAgent | null;
  /** True when the tag itself picked the agent rather than the default fallback. */
  byTag: boolean;
}

/**
 * The agent an AI node with `tag` runs on, by the backend's rule: the agent
 * holding the tag, else the default agent, else none.
 */
export function resolveAgentForTag(agents: AiAgent[], tag: string): AgentForTag {
  const tagged = tag.trim()
    ? agents.find((agent) => agent.tags.some((held) => sameTag(held, tag)))
    : undefined;
  if (tagged) return { agent: tagged, byTag: true };
  return { agent: agents.find((agent) => agent.isDefault) ?? null, byTag: false };
}
