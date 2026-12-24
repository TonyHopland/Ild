import type { AgentAdapterDescriptor } from "../../types";

// Antigravity runs on a Gemini API key or a Google sign-in, not a Base URL.
export const isAntigravity = (type: string) => type.toLowerCase() === "agy";

// Matched case-insensitively: the API accepts and stores a type verbatim but
// resolves its adapter ignoring case.
export const adapterFor = (adapters: AgentAdapterDescriptor[], type: string) =>
  adapters.find((a) => a.type.toLowerCase() === type.toLowerCase());

/**
 * A JSON value laid out for reading; anything else as it is. Only the space around it changes:
 * parsing and writing it again would round a large number and drop the ".0" of one.
 */
export const prettyJson = (json: string) => {
  try {
    JSON.parse(json);
  } catch {
    return json;
  }
  let depth = 0;
  const line = () => "\n" + "  ".repeat(depth);
  // A string, a run of space, or one of the marks that shape the layout; the rest is kept.
  return json.replace(
    /("(?:[^"\\]|\\.)*")|\s+|([{[])\s*([}\]])|([{[])|([}\]])|([,:])/g,
    (_, text, open, close, down, up, mark) => {
      if (text) return text;
      if (open) return open + close;
      if (down) {
        depth++;
        return down + line();
      }
      if (up) {
        depth--;
        return line() + up;
      }
      if (mark) return mark === "," ? "," + line() : ": ";
      return "";
    },
  );
};
