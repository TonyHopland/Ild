import type { AiAgent } from "../types";

/** An agent with no settings of its own, under a provider of the same name. */
export const makeAgent = (declared: Partial<AiAgent> = {}): AiAgent => {
  const name = declared.name ?? "Claude";
  return {
    id: "p1",
    aiProviderId: declared.id ?? "p1",
    providerName: name,
    providerType: "claude-code",
    name,
    isDefault: false,
    parallelism: null,
    model: null,
    effectiveModel: "",
    customMcpServersJson: null,
    extraArgs: null,
    opencodeConfigJson: null,
    tags: [],
    ...declared,
  };
};
