import type { LoopTemplate } from "../types";

/** The loop templates a work item can be given: the engine skips archived ones. */
export function pickableTemplates(templates: LoopTemplate[]): LoopTemplate[] {
  return templates.filter((t) => !t.isArchived);
}

/** The engine matches a tag to a loop template by name, ignoring case. */
export function sameTag(a: string, b: string): boolean {
  return a.trim().toLowerCase() === b.trim().toLowerCase();
}

/** The loop template a tag names, if any. */
export function loopNamedBy(tag: string, templates: LoopTemplate[]): LoopTemplate | undefined {
  return pickableTemplates(templates).find((t) => sameTag(t.name, tag));
}

/** A comma-separated tag field as a list. */
export function splitTags(text: string): string[] {
  return text
    .split(",")
    .map((t) => t.trim())
    .filter(Boolean);
}
