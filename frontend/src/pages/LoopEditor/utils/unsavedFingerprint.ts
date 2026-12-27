import type { LoopTemplateExport } from "../../../types";

/**
 * What of a loop counts as an edit. Looking around does not: which groups are
 * open is left out, and so is how far opening them pushed nodes aside
 * (`config.__pushed`). Positions are rounded so that pushing and moving back
 * compares equal.
 */
export function unsavedFingerprint(document: LoopTemplateExport): string {
  const round = (value: number) => Math.round(value * 1000) / 1000;
  return JSON.stringify({
    ...document,
    nodes: document.nodes.map((node) => {
      const { __pos, __group, __pushed, ...config } = node.config as Record<string, unknown> & {
        __pos: { x: number; y: number };
        __group?: { id: string; name: string };
        __pushed?: Record<string, { dx: number; dy: number }>;
      };
      let { x, y } = __pos;
      for (const push of Object.values(__pushed ?? {})) {
        x -= push.dx;
        y -= push.dy;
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
