import { useEffect, useState } from "react";
import type { NeedsYou } from "../../hooks/useNeedsYou";
import { workItemService } from "../../services/auth";
import type { WorkItem } from "../../types";

const listedItems = (entries: NeedsYou) =>
  new Map(
    (Array.isArray(entries) ? entries : []).flatMap((e): [string, WorkItem][] =>
      e.item ? [[e.item.id, e.item]] : [],
    ),
  );

/**
 * The work item a request is about, by id: the listed one, or else one read while `needed`, and
 * again whenever the list is. None for an item not read yet, or that could not be.
 */
export function useRequestWorkItems(
  entries: NeedsYou,
  needed: boolean,
): (id: string) => WorkItem | undefined {
  const [read, setRead] = useState<ReadonlyMap<string, WorkItem>>(() => new Map());

  useEffect(() => {
    if (!needed || !Array.isArray(entries)) return;
    let active = true;
    const listed = listedItems(entries);
    const unlisted = new Set(
      entries.flatMap((e) =>
        e.type === "request" && e.request.workItemId && !listed.has(e.request.workItemId)
          ? [e.request.workItemId]
          : [],
      ),
    );
    for (const id of unlisted)
      workItemService
        .getById(id)
        .then((item) => {
          if (active) setRead((prev) => new Map(prev).set(id, item));
        })
        .catch(() => {});
    return () => {
      active = false;
    };
  }, [entries, needed]);

  const listed = listedItems(entries);
  return (id) => listed.get(id) ?? read.get(id);
}
