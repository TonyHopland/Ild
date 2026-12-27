import { useCallback, useState, type Dispatch, type SetStateAction } from "react";
import { useIsMobile } from "../hooks/useIsMobile";
import type { Repository } from "../types";
import {
  compareTags,
  EMPTY_TASKBOARD_FILTER,
  isFilterActive,
  sameTag,
  type TaskboardFilter,
} from "../utils/taskboardFilter";
import { makeLoopTagMatcher } from "../utils/workItemJson";
import Icon from "./Icon";
import Sheet from "./Sheet";
import "./WorkItemFilters.css";

/** A filter of a page's own, on or off, shown as a chip beside the tags. */
export interface ToggleFilter {
  label: string;
  on: boolean;
  onChange: (on: boolean) => void;
}

/**
 * The filters over work items: search, repository and tags. All in a row on a wide screen;
 * on a phone the search, with the rest in a sheet behind a Filters button.
 */
export default function WorkItemFilters({
  filter,
  onChange,
  repositories,
  tags,
  loopTemplateNames,
  toggle,
}: {
  filter: TaskboardFilter;
  onChange: Dispatch<SetStateAction<TaskboardFilter>>;
  repositories: Repository[];
  /** The tags in use. */
  tags: string[];
  loopTemplateNames: string[];
  toggle?: ToggleFilter;
}) {
  const isMobile = useIsMobile();
  const [open, setOpen] = useState(false);
  const close = useCallback(() => setOpen(false), []);

  const toggleTag = (tag: string) => {
    onChange((prev) => ({
      ...prev,
      tags: prev.tags.some((t) => sameTag(t, tag))
        ? prev.tags.filter((t) => !sameTag(t, tag))
        : [...prev.tags, tag],
    }));
  };
  const repositoryOptions = [...repositories].sort((a, b) => a.name.localeCompare(b.name));
  // A selected tag keeps its chip after its last use is gone, so it can still be unselected.
  const tagChips = [
    ...tags,
    ...filter.tags.filter((tag) => !tags.some((option) => sameTag(option, tag))),
  ].sort(compareTags);
  const isLoopTag = makeLoopTagMatcher(loopTemplateNames);
  const activeCount = (filter.repositoryId ? 1 : 0) + filter.tags.length + (toggle?.on ? 1 : 0);

  const controls = (
    <>
      <select
        className="filter-select work-item-filter-repo"
        aria-label="Filter by repository"
        value={filter.repositoryId}
        onChange={(e) => onChange((prev) => ({ ...prev, repositoryId: e.target.value }))}
      >
        <option value="">All repositories</option>
        {repositoryOptions.map((repo) => (
          <option key={repo.id} value={repo.id}>
            {repo.name}
          </option>
        ))}
      </select>
      {tagChips.length > 0 && (
        <div className="work-item-filter-tags" role="group" aria-label="Filter by tag">
          {tagChips.map((tag) => {
            const active = filter.tags.some((selected) => sameTag(selected, tag));
            const loop = isLoopTag(tag);
            return (
              <button
                key={tag}
                type="button"
                className={`work-item-filter-tag${loop ? " work-item-filter-tag--loop" : ""}${
                  active ? " is-active" : ""
                }`}
                aria-pressed={active}
                onClick={() => toggleTag(tag)}
              >
                {loop && <Icon name="loop" size={12} />}
                {tag}
              </button>
            );
          })}
        </div>
      )}
      {toggle && (
        <div className="work-item-filter-tags">
          <button
            type="button"
            className={`work-item-filter-tag${toggle.on ? " is-active" : ""}`}
            aria-pressed={toggle.on}
            onClick={() => toggle.onChange(!toggle.on)}
          >
            {toggle.label}
          </button>
        </div>
      )}
      {(isFilterActive(filter) || toggle?.on) && (
        <button
          type="button"
          className="work-item-filter-clear"
          onClick={() => {
            onChange(EMPTY_TASKBOARD_FILTER);
            toggle?.onChange(false);
          }}
        >
          Clear filters
        </button>
      )}
    </>
  );

  return (
    <>
      <div className="work-item-filter" role="search">
        <input
          type="search"
          className="filter-select work-item-filter-search"
          placeholder="Search title or #id"
          aria-label="Search work items"
          value={filter.search}
          onChange={(e) => onChange((prev) => ({ ...prev, search: e.target.value }))}
        />
        {isMobile ? (
          <button
            type="button"
            className="btn btn-secondary work-item-filters-button"
            aria-haspopup="dialog"
            aria-expanded={open}
            onClick={() => setOpen(true)}
          >
            <Icon name="filter" />
            Filters
            {activeCount > 0 && (
              <span className="work-item-filters-count">
                {activeCount}
                <span className="sr-only"> on</span>
              </span>
            )}
          </button>
        ) : (
          controls
        )}
      </div>
      {isMobile && open && (
        <Sheet title="Filters" onClose={close}>
          <div className="work-item-filter work-item-filter--sheet">{controls}</div>
          <button type="button" className="btn btn-primary work-item-filters-done" onClick={close}>
            Show results
          </button>
        </Sheet>
      )}
    </>
  );
}
