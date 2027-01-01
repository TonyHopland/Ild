import { useEffect, useLayoutEffect, useRef, useState, useSyncExternalStore } from "react";
import { useSearchParams } from "react-router";
import { RequestDrafts } from "../../components/requestDrafts";
import WorkItemFilters from "../../components/WorkItemFilters";
import { AnswerDrafts, notDelivered } from "../../components/workitem-v2/answerDrafts";
import {
  RenderedPromptCacheContext,
  type RenderedPromptCache,
} from "../../hooks/useRenderedPrompt";
import { useHasOtherIlds } from "../../hooks/useHasOtherIlds";
import { useIsMobile } from "../../hooks/useIsMobile";
import { useNeedsYou, useNeedsYouRefresh, type NeedsYouEntry } from "../../hooks/useNeedsYou";
import { loopTemplateService, repositoryService, workItemService } from "../../services/auth";
import type { Repository } from "../../types";
import { CLAIM_REFRESH_MS, holderElsewhere } from "../../utils/claim";
import { isShortcutEvent } from "../../utils/keyboard";
import { countNeedsYou, waitsElsewhere } from "../../utils/needsYou";
import { parksItem, requestKindLabel } from "../../utils/requests";
import { itemRepositoryName, repositoryName } from "../../utils/repositoryName";
import {
  EMPTY_TASKBOARD_FILTER,
  isFilterActive,
  matchesTaskboardFilter,
} from "../../utils/taskboardFilter";
import InboxDetail, { type RequestSettled } from "./InboxDetail";
import InboxList from "./InboxList";
import { isAgentRequest } from "./inboxEntry";
import { useMovedOnHold } from "./useMovedOnHold";
import { useRequestWorkItems } from "./useRequestWorkItems";
import { useTypingGuard } from "./useTypingGuard";
import "./NeedsYou.css";

/**
 * Everything waiting for a person, newest first, as an inbox: the list on the left, the selected
 * entry in full on the right, where it is answered. J and K move through the list, and the selection
 * is in the address (`?item=`): with none there the first entry is put in it once, so a later arrival
 * does not take its place, except on a phone, which opens on the list. Every pending request is shown
 * as its card, and every run parked for them. The Board's filters narrow the list by the work item an entry is
 * about; a request that concerns none (a global variable or loop template change a chat or grant asked for) shows
 * only while none of them is on.
 */
export default function NeedsYou() {
  const entries = useNeedsYou();
  const refresh = useNeedsYouRefresh();
  const [repositories, setRepositories] = useState<Repository[]>([]);
  const [repositoriesLoaded, setRepositoriesLoaded] = useState(false);
  const [repositoriesFailed, setRepositoriesFailed] = useState(false);
  const [filter, setFilter] = useState(EMPTY_TASKBOARD_FILTER);
  const [thisIldOnly, setThisIldOnly] = useState(false);
  const [tags, setTags] = useState<string[]>([]);
  const [loopTemplateNames, setLoopTemplateNames] = useState<string[]>([]);
  // A refusal that took the request off the list (it was decided or went stale first) stays here until dismissed.
  // One that left the request pending is shown on its card and is not kept.
  const [refusals, setRefusals] = useState<Record<string, string>>({});
  // One read of each parked run's prompt serves its row and its detail, and goes once the run is no longer waiting.
  const [prompts] = useState<RenderedPromptCache>(() => new Map());
  const [drafts] = useState(() => new AnswerDrafts());
  const undelivered = useSyncExternalStore(drafts.subscribe, drafts.movedOn);
  const [requestDrafts] = useState(() => new RequestDrafts());
  const [params, setParams] = useSearchParams();
  useTypingGuard();
  const requested = params.get("item");
  const listed = new Set(
    (Array.isArray(entries) ? entries : []).flatMap((e) =>
      e.type === "request" ? [e.request.id] : [],
    ),
  );

  // A request that is decided or no longer waits is off the list, and its draft goes with it, unless it is
  // held for a rejection that has not landed; a list that could not be read says nothing about that.
  useEffect(() => {
    if (Array.isArray(entries)) requestDrafts.keepOnly(listed);
  });

  // Typed text whose run no longer waits is shown as not delivered. A request stands for the run it parks.
  useEffect(() => {
    if (!Array.isArray(entries)) return;
    const taken = entries.flatMap(({ item }): [string, string][] => {
      const holder = item && holderElsewhere(item);
      return holder ? [[item.id, holder.name]] : [];
    });
    drafts.keepWaiting(
      entries.flatMap((e) => e.item?.currentLoopRunId ?? []),
      new Map(taken),
    );
  }, [drafts, entries]);

  const someElsewhere = Array.isArray(entries) && entries.some(waitsElsewhere);
  useEffect(() => {
    if (!someElsewhere) return;
    const timer = setInterval(() => void refresh(), CLAIM_REFRESH_MS);
    return () => clearInterval(timer);
  }, [someElsewhere, refresh]);

  useEffect(() => {
    let active = true;
    repositoryService
      .getEvery()
      .then((list) => {
        if (!active) return;
        setRepositories(list);
        setRepositoriesLoaded(true);
      })
      .catch(() => {
        if (active) setRepositoriesFailed(true);
      });
    return () => {
      active = false;
    };
  }, []);

  useEffect(() => {
    let active = true;
    loopTemplateService
      .getEvery()
      .then((templates) => {
        if (active) setLoopTemplateNames(templates.map((t) => t.name));
      })
      .catch(() => {});
    return () => {
      active = false;
    };
  }, []);

  useEffect(() => {
    let active = true;
    workItemService
      .getTags()
      .then((inUse) => {
        if (active) setTags(inUse);
      })
      .catch(() => {});
    return () => {
      active = false;
    };
  }, [entries]);

  const offersThisIldOnly = useHasOtherIlds(true) || someElsewhere;
  const requestItems = useRequestWorkItems(
    entries,
    filter.search.trim() !== "" || filter.tags.length > 0,
  );
  const matches = (e: NeedsYouEntry) => {
    if (offersThisIldOnly && thisIldOnly && waitsElsewhere(e)) return false;
    if (!isFilterActive(filter)) return true;
    if (e.type === "parked") return matchesTaskboardFilter(e.item, filter);
    const { workItemId, workItemTitle, unconfirmedRepositoryId } = e.request;
    if (!workItemId) return false;
    return matchesTaskboardFilter(
      requestItems.itemOf(workItemId) ?? {
        id: workItemId,
        title: workItemTitle ?? "",
        repositoryId: e.repositoryId,
        unconfirmedRepositoryId,
      },
      filter,
    );
  };
  const shown = (Array.isArray(entries) ? entries : []).filter(matches);
  const sections = [
    {
      title: "Waiting for you",
      entries: shown.filter((e) => !isAgentRequest(e) && !waitsElsewhere(e)),
    },
    { title: "Agent requests", entries: shown.filter(isAgentRequest) },
    { title: "On other ILDs", entries: shown.filter(waitsElsewhere), apart: true },
  ];
  const ordered = sections.flatMap((section) => section.entries);

  // An entry that was listed here and is gone (it was answered) hands the selection to the one now in
  // its place. An address that names one never listed is a stale link, and selects nothing.
  const lastIndex = useRef(0);
  const seen = useRef(new Set<string>());
  const all = Array.isArray(entries) ? entries : [];
  const unseen =
    requested !== null && !seen.current.has(requested) && !all.some((e) => e.id === requested);
  // A link to a parked item that a request now stands for leads to the request.
  const standIn = unseen
    ? ordered.find(
        (e) =>
          e.type === "request" &&
          parksItem(e.request) &&
          `parked:${e.request.workItemId}` === requested,
      )
    : undefined;
  const staleId = unseen && !standIn && Array.isArray(entries) ? requested : null;
  const selected =
    staleId || requested === null
      ? null
      : (standIn ??
        ordered.find((e) => e.id === requested) ??
        ordered[Math.min(lastIndex.current, ordered.length - 1)] ??
        null);
  useEffect(() => {
    for (const entry of all) seen.current.add(entry.id);
  });
  const selectedIndex = selected ? ordered.indexOf(selected) : -1;
  useEffect(() => {
    if (selectedIndex >= 0) lastIndex.current = selectedIndex;
  }, [selectedIndex]);
  const gone =
    requested !== null && !staleId && Array.isArray(entries) && selected?.id !== requested;
  useEffect(() => {
    if (gone) setParams(selected ? { item: selected.id } : {}, { replace: true });
  }, [gone, selected?.id, setParams]);
  // Nothing can be answered until the address names it, so an answer goes to the item that was shown.
  const isMobile = useIsMobile();
  const pinId = requested === null && !isMobile ? ordered[0]?.id : undefined;
  useEffect(() => {
    if (pinId) setParams({ item: pinId }, { replace: true });
  }, [pinId, setParams]);

  const waitingRuns = Array.isArray(entries)
    ? entries.flatMap((e) => (e.type === "parked" ? [e.item.currentLoopRunId] : [])).join("\n")
    : null;
  useEffect(() => {
    if (waitingRuns === null) return;
    const waiting = waitingRuns.split("\n");
    for (const key of prompts.keys())
      if (!waiting.includes(key.slice(0, key.indexOf("|")))) prompts.delete(key);
  }, [prompts, waitingRuns]);

  const inboxRef = useRef<HTMLDivElement>(null);
  // A link that a request stands in for was followed by the person, so it is not held.
  const hold = useMovedOnHold(gone && !standIn, selected?.id ?? null, inboxRef);
  const select = (id: string | null) => {
    hold.release();
    setParams(id ? { item: id } : {}, { replace: true });
  };

  const orderedIds = ordered.map((e) => e.id).join("\n");
  // A layout effect, so a key pressed right after a selection is drawn moves from that selection.
  useLayoutEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      const key = e.key.toLowerCase();
      if ((key !== "j" && key !== "k") || !isShortcutEvent(e, inboxRef.current)) return;
      const ids = orderedIds.split("\n");
      const at = selected ? ids.indexOf(selected.id) : -1;
      const next = ids[Math.min(ids.length - 1, Math.max(0, at + (key === "j" ? 1 : -1)))];
      if (!next) return;
      e.preventDefault();
      select(next);
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [orderedIds, selected?.id]);

  const repositoryNameOf = (entry: NeedsYouEntry) =>
    itemRepositoryName(
      {
        repositoryId: entry.repositoryId,
        repositoryAddress: entry.item?.repositoryAddress,
      },
      (id) => repositoryName(id, repositories, repositoriesLoaded),
    );

  const repositoryLookup = {
    repositories,
    loaded: repositoriesLoaded,
    failed: repositoriesFailed,
  };
  const emptyNote =
    entries === "failed"
      ? null
      : entries === null
        ? "Loading..."
        : ordered.length === 0 && entries.length > 0
          ? "Nothing matches the filters"
          : countNeedsYou(entries) > 0
            ? "Nothing that matches the filters needs you here"
            : "Nothing needs you right now";
  // A link's item is not yet known to wait or not while the list loads.
  const unselectedNote =
    entries === "failed" || pinId
      ? null
      : entries === null && requested !== null
        ? "Loading..."
        : "Select an item";
  const onRequestSettled: RequestSettled = (request, refusal, decided, stillPending) => {
    const id = request.id;
    if (decided || !refusal || stillPending) {
      setRefusals((prev) => Object.fromEntries(Object.entries(prev).filter(([k]) => k !== id)));
      return;
    }
    const text = `${requestKindLabel(request.kind)}: ${refusal}`;
    setRefusals((prev) => ({ ...prev, [id]: text }));
  };

  return (
    <div className="page-container needs-you">
      <h1 className="sr-only">Needs you</h1>
      {/* An open item on a phone gets the room; the filters are the page's, so they stay. */}
      {!(isMobile && requested !== null) && (
        <div className="needs-you-filters">
          <WorkItemFilters
            filter={filter}
            onChange={setFilter}
            repositories={repositories}
            tags={tags}
            loopTemplateNames={loopTemplateNames}
            toggle={
              offersThisIldOnly
                ? { label: "This ILD only", on: thisIldOnly, onChange: setThisIldOnly }
                : undefined
            }
          />
        </div>
      )}
      {repositoriesFailed && (
        <p className="needs-you-error" role="alert">
          The repositories could not be read, so the list cannot be narrowed by one.
        </p>
      )}
      {requestItems.failed && (
        <p className="needs-you-error" role="alert">
          Some work items could not be read, so their requests are matched by id, title and
          repository only.
        </p>
      )}
      {Object.entries(refusals)
        .filter(([id]) => !listed.has(id))
        .map(([id, text]) => (
          <p key={id} className="needs-you-error" role="alert">
            {text}{" "}
            <button
              type="button"
              className="btn btn-sm btn-ghost"
              onClick={() =>
                setRefusals((prev) =>
                  Object.fromEntries(Object.entries(prev).filter(([k]) => k !== id)),
                )
              }
            >
              Dismiss
            </button>
          </p>
        ))}
      {undelivered.map((answer, i) => (
        <div key={i} className="needs-you-error" role="alert">
          <p>
            #{answer.workItemId}
            {answer.claimedBy ? " " : ": "}
            {notDelivered(answer).replace(/^./, (first) => first.toLowerCase())}
          </p>
          {answer.text && <blockquote className="needs-you-undelivered">{answer.text}</blockquote>}
          <button
            type="button"
            className="btn btn-sm btn-ghost"
            onClick={() => drafts.dismissMovedOn(answer)}
          >
            Dismiss
          </button>
        </div>
      ))}
      {entries === "failed" && (
        <p className="needs-you-error" role="alert">
          What is waiting for you could not be read. It tries again when something changes.
        </p>
      )}
      <RenderedPromptCacheContext value={prompts}>
        <div
          ref={inboxRef}
          className="needs-you-inbox"
          data-detail={requested === null ? "closed" : "open"}
        >
          <InboxList
            sections={sections}
            emptyNote={emptyNote}
            selectedId={selected?.id ?? null}
            repositoryNameOf={repositoryNameOf}
            onSelect={select}
          />
          <InboxDetail
            entry={selected}
            staleId={staleId}
            unselectedNote={unselectedNote}
            repository={selected && repositoryNameOf(selected)}
            repositories={repositoryLookup}
            drafts={drafts}
            requestDrafts={requestDrafts}
            refresh={refresh}
            onRequestSettled={onRequestSettled}
            onBack={() => select(null)}
            onClickCapture={hold.onClickCapture}
          />
        </div>
      </RenderedPromptCacheContext>
    </div>
  );
}
