import type { AgentAdapterDescriptor } from "../../types";

// Antigravity runs on a Gemini API key or a Google sign-in, not a Base URL.
export const isAntigravity = (type: string) => type.toLowerCase() === "agy";

// Matched case-insensitively: the API accepts and stores a type verbatim but
// resolves its adapter ignoring case.
export const adapterFor = (adapters: AgentAdapterDescriptor[], type: string) =>
  adapters.find((a) => a.type.toLowerCase() === type.toLowerCase());

/** A JSON value laid out for reading; anything else as it is. */
export const prettyJson = (json: string) => {
  try {
    return JSON.stringify(JSON.parse(json), null, 2);
  } catch {
    return json;
  }
};
