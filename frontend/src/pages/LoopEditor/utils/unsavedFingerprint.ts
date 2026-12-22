import type { LoopTemplateExport } from "../../../types";
import type { RoomPushes } from "../../../utils/loopGroups";

/**
 * What of a loop counts as an edit. Looking around does not: which groups are
 * open is left out, and so is how far opening them pushed nodes aside. Positions
 * are rounded so that pushing and moving back compares equal.
 */
export function unsavedFingerprint(
  document: LoopTemplateExport,
  pushes: ReadonlyMap<string, RoomPushes> = new Map(),
): string {
  const round = (value: number) => Math.round(value * 1000) / 1000;
  return JSON.stringify({
    ...document,
    nodes: document.nodes.map((node) => {
      const { __pos, __group, ...config } = node.config as Record<string, unknown> & {
        __pos: { x: number; y: number };
        __group?: { id: string; name: string };
      };
      let { x, y } = __pos;
      for (const pushed of pushes.values()) {
        x -= pushed[node.id]?.dx ?? 0;
        y -= pushed[node.id]?.dy ?? 0;
      }
      return {
        ...node,
        config: {
          ...config,
          __pos: { x: round(x), y: round(y) },
          __group: __group && { id: __group.id, name: __group.name },
        },
      };
    }),
  });
}
