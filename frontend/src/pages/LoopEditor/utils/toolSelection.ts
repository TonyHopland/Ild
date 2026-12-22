import type { AiAgent } from "../../../types";

/**
 * The tool keys an AI node starts with, given its saved `toolAllowlist`.
 * Mirrors the backend's `AiToolCatalog.NormalizeSelectedToolKeys`: unsupported
 * keys are dropped and an empty result means the adapter defaults — except where
 * the type reports `emptyToolSelectionMeansNone` (a type whose only tool is
 * "ild"), where a saved list without it means ILD off.
 */
export function resolveToolSelection(agent: AiAgent | null, configuredTools: unknown): string[] {
  const supportedTools = agent?.supportedTools ?? [];
  if (supportedTools.length === 0) return [];

  // The backend matches saved keys case-insensitively, so "ILD" must tick ILD here too.
  const canonicalKeys = new Map(supportedTools.map((tool) => [tool.key.toLowerCase(), tool.key]));
  const explicitTools = Array.isArray(configuredTools)
    ? [
        ...new Set(
          configuredTools.flatMap((tool) => {
            const key =
              typeof tool === "string" ? canonicalKeys.get(tool.toLowerCase()) : undefined;
            return key ? [key] : [];
          }),
        ),
      ]
    : [];

  if (explicitTools.length > 0) return explicitTools;
  if (agent?.emptyToolSelectionMeansNone === true && Array.isArray(configuredTools))
    return explicitTools;

  return supportedTools.filter((tool) => tool.defaultEnabled).map((tool) => tool.key);
}
