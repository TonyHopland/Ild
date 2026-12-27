import { useEffect, useRef } from "react";
import RelativeTime from "../../components/RelativeTime";
import { useFeedbackPrompt } from "../../hooks/useRenderedPrompt";
import type { NeedsYouEntry } from "../../utils/needsYou";
import { pillClass } from "../../utils/labels";
import { freeReasonOf, idOf, kindOf, summaryOf, titleOf } from "./inboxEntry";

function Summary({ entry }: { entry: NeedsYouEntry }) {
  const prompt = useFeedbackPrompt(entry.type === "parked" ? entry.item : null);
  const summary = summaryOf(entry, prompt);
  if (!summary) return null;
  const whole = freeReasonOf(entry) ? " needs-you-row-summary--whole" : "";
  return <span className={`needs-you-row-summary${whole}`}>{summary}</span>;
}

function Row({
  entry,
  selected,
  repository,
  onSelect,
}: {
  entry: NeedsYouEntry;
  selected: boolean;
  repository: string | null;
  onSelect: () => void;
}) {
  const ref = useRef<HTMLButtonElement>(null);
  useEffect(() => {
    if (selected) ref.current?.scrollIntoView?.({ block: "nearest" });
  }, [selected]);
  const kind = kindOf(entry);
  const id = idOf(entry);
  return (
    <li>
      <button
        ref={ref}
        type="button"
        className={`needs-you-row${selected ? " needs-you-row--selected" : ""}`}
        aria-current={selected ? "true" : undefined}
        data-testid="inbox-row"
        data-entry-id={entry.id}
        onClick={onSelect}
      >
        <span className="needs-you-row-meta">
          <span className={pillClass(kind.tone)}>{kind.label}</span>
          {repository && <span className="needs-you-row-repo">{repository}</span>}
          <RelativeTime at={entry.at} />
        </span>
        <span className="needs-you-row-title">
          {id && <span className="needs-you-row-id">{id}</span>} {titleOf(entry)}
        </span>
        <Summary entry={entry} />
      </button>
    </li>
  );
}

export interface InboxSection {
  title: string;
  /** Nothing for the person to do here, so the list still counts as empty without the other sections. */
  apart?: boolean;
  entries: NeedsYouEntry[];
}

/** What waits for the person, one row each, in sections, with the keys that move through it. */
export default function InboxList({
  sections,
  emptyNote,
  selectedId,
  repositoryNameOf,
  onSelect,
}: {
  /** Said in place of the rows when there are none. */
  emptyNote: string | null;
  sections: InboxSection[];
  selectedId: string | null;
  repositoryNameOf: (entry: NeedsYouEntry) => string | null;
  onSelect: (id: string) => void;
}) {
  return (
    <nav className="needs-you-list" aria-label="Waiting for you">
      <div className="needs-you-scroll">
        {sections.every((section) => section.apart || section.entries.length === 0) &&
          emptyNote && <p className="needs-you-empty">{emptyNote}</p>}
        {sections
          .filter((section) => section.entries.length > 0)
          .map((section) => (
            <section key={section.title} className="needs-you-section">
              <h2 className="needs-you-section-title">
                {section.title} <span>{section.entries.length}</span>
              </h2>
              <ul>
                {section.entries.map((entry) => (
                  <Row
                    key={entry.id}
                    entry={entry}
                    selected={entry.id === selectedId}
                    repository={repositoryNameOf(entry)}
                    onSelect={() => onSelect(entry.id)}
                  />
                ))}
              </ul>
            </section>
          ))}
      </div>
      <p className="needs-you-keys">
        <kbd>J</kbd>
        <kbd>K</kbd> move through the list · <kbd>1</kbd>
        <kbd>2</kbd>
        <kbd>3</kbd>… press an answer
      </p>
    </nav>
  );
}
