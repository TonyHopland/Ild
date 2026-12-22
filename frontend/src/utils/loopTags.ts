import type { LoopTemplate } from "../types";
import { sameTag } from "./taskboardFilter";

/** The loop templates a work item can be given: the engine skips archived ones. */
export function pickableTemplates(templates: LoopTemplate[]): LoopTemplate[] {
  return templates.filter((t) => !t.isArchived);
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

/** The field without `tag`; untouched, as typed, when it does not hold it. */
export function withoutTag(text: string, tag: string): string {
  const tags = splitTags(text);
  const kept = tags.filter((t) => !sameTag(t, tag));
  return kept.length === tags.length ? text : kept.join(", ");
}
