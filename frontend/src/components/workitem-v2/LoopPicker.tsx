import type { LoopTemplate } from "../../types";

interface LoopPickerProps {
  /** The loops to choose from: the non-archived templates. */
  templates: LoopTemplate[];
  /** The chosen loop's name, which is also the tag that makes it run; empty when none. */
  value: string;
  onChange: (name: string) => void;
  /** Whether the item cannot be saved without one. */
  required?: boolean;
  /** Said under the cards when Create or Update is pressed with none chosen. */
  error?: string | null;
  /** Why there is no list to choose from yet; said instead of the cards and the error. */
  unavailable?: string | null;
  /** Names the group for the label above it. */
  labelId: string;
  /** Lets the form focus the picker when it reports a missing choice. */
  firstInputId?: string;
}

/**
 * Which loop runs the work item, as one card per template. Choosing one sets that
 * loop's tag, so the engine still picks the loop by tag.
 */
export default function LoopPicker({
  templates,
  value,
  onChange,
  required = false,
  error,
  unavailable,
  labelId,
  firstInputId,
}: LoopPickerProps) {
  const problem = error && (
    <small id={`${labelId}-error`} className="form-hint is-error">
      {error}
    </small>
  );
  if (unavailable) {
    return (
      <small
        id={firstInputId}
        tabIndex={-1}
        role="status"
        className={error ? "form-hint is-error" : "form-hint"}
      >
        {unavailable}
      </small>
    );
  }
  if (templates.length === 0) {
    return (
      <>
        <small className="form-hint">
          There are no loops yet. Create one on the Loops page; until then nothing runs this item.
        </small>
        {problem}
      </>
    );
  }
  return (
    <>
      <div
        className="loop-picker"
        role="radiogroup"
        aria-labelledby={labelId}
        aria-required={required}
        aria-invalid={error ? true : undefined}
        aria-describedby={error ? `${labelId}-error` : undefined}
      >
        {templates.map((t, i) => (
          <label key={t.id} className={`loop-picker-card${t.name === value ? " is-selected" : ""}`}>
            <input
              id={i === 0 ? firstInputId : undefined}
              type="radio"
              name={`${labelId}-loop`}
              value={t.name}
              checked={t.name === value}
              onChange={() => onChange(t.name)}
            />
            <span className="loop-picker-name">{t.name}</span>
            {t.description && <span className="loop-picker-description">{t.description}</span>}
          </label>
        ))}
      </div>
      {problem}
    </>
  );
}
