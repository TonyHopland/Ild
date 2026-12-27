import { useEffect, useState } from "react";
import type { NeedsYou } from "../../hooks/useNeedsYou";
import { useLatest } from "../../hooks/useLatest";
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
 * again whenever the list is. None for an item not read yet, or that could not be; `failed` says
 * that one the list needs is missing for that reason.
 */
export function useRequestWorkItems(
  entries: NeedsYou,
  needed: boolean,
): { itemOf: (id: string) => WorkItem | undefined; failed: boolean } {
  const [read, setRead] = useState<ReadonlyMap<string, WorkItem>>(() => new Map());
  const [refused, setRefused] = useState<ReadonlySet<string>>(() => new Set());

  const listed = listedItems(entries);
  const unlisted = (Array.isArray(entries) ? entries : []).flatMap((e) =>
    e.type === "request" && e.request.workItemId && !listed.has(e.request.workItemId)
      ? [e.request.workItemId]
      : [],
  );
  const wanted = useLatest(unlisted);

  useEffect(() => {
    if (!needed) return;
    let active = true;
    for (const id of new Set(wanted.current))
      workItemService
        .getById(id)
        .then((item) => {
          if (active) setRead((prev) => new Map(prev).set(id, item));
        })
        .catch(() => {
          if (active) setRefused((prev) => new Set(prev).add(id));
        });
    return () => {
      active = false;
    };
  }, [entries, needed, wanted]);

  return {
    itemOf: (id) => listed.get(id) ?? read.get(id),
    failed: needed && unlisted.some((id) => refused.has(id) && !read.has(id)),
  };
}
