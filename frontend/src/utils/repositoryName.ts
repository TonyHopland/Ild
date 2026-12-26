import type { Repository, WorkItem } from "../types";

export const UNKNOWN_REPOSITORY = "Unknown repository";

/**
 * A repository id in words: its name; "Unknown repository" once the loaded list
 * is known not to hold it, never the bare id; and null until the list has
 * loaded, so nothing is claimed either way.
 */
export function repositoryName(
  id: string,
  repositories: readonly Repository[],
  loaded: boolean,
): string | null {
  const repo = repositories.find((r) => r.id === id);
  if (repo) return repo.name;
  return loaded ? UNKNOWN_REPOSITORY : null;
}

/** The repository of a work item in words: its name here, or the address the item names it by. */
export function itemRepositoryName(
  item: Pick<WorkItem, "repositoryId" | "repositoryAddress">,
  nameOf: (id: string) => string | null | undefined,
): string | null {
  return (item.repositoryId ? nameOf(item.repositoryId) : item.repositoryAddress) ?? null;
}
