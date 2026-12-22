import type { AiAgent } from "../types";

/** The agent's name, with its provider's where the two differ. */
export function agentLabel(agent: Pick<AiAgent, "name" | "providerName">): string {
  return agent.name === agent.providerName ? agent.name : `${agent.name} (${agent.providerName})`;
}
