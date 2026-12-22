import type { AgentAdapterDescriptor } from "../../types";

/** The adapter config fields that are settings: saved on a provider, inherited by its agents. */
export const SETTING_FIELDS = ["customMcpServersJson", "opencodeConfigJson", "extraArgs"] as const;

export type SettingField = (typeof SETTING_FIELDS)[number];

export const isSettingField = (name: string): name is SettingField =>
  (SETTING_FIELDS as readonly string[]).includes(name);

// Antigravity runs on a Gemini API key or a Google sign-in, not a Base URL.
export const isAntigravity = (type: string) => type.toLowerCase() === "agy";

// Matched case-insensitively: the API accepts and stores a type verbatim but
// resolves its adapter ignoring case.
export const adapterFor = (adapters: AgentAdapterDescriptor[], type: string) =>
  adapters.find((a) => a.type.toLowerCase() === type.toLowerCase());
