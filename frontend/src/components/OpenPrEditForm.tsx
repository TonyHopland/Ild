import { useId, useState } from "react";
import MarkdownRenderer from "./MarkdownRenderer";
import type { OpenPrEdit } from "../types";

/** The server's limits for a pull request's title and description. */
const MAX_TITLE_LENGTH = 512;
const MAX_DESCRIPTION_LENGTH = 65536;

interface OpenPrEditFormProps {
  branch: string;
  target: string;
  draft: OpenPrEdit;
  onChange: (draft: OpenPrEdit) => void;
}

/**
 * The title and description of a pull request a person is asked to open, to change before approving
 * it; the description is markdown, written or previewed. Branch and target are shown, not edited.
 */
export default function OpenPrEditForm({ branch, target, draft, onChange }: OpenPrEditFormProps) {
  const id = useId();
  const [previewing, setPreviewing] = useState(false);
  return (
    <div className="open-pr-edit" data-testid="open-pr-edit">
      <p className="request-subject">
        <code>{branch}</code> → <code>{target}</code>
      </p>
      <div className="form-group">
        <label htmlFor={`${id}-title`}>Title</label>
        <input
          id={`${id}-title`}
          type="text"
          value={draft.title}
          onChange={(e) => onChange({ ...draft, title: e.target.value })}
          maxLength={MAX_TITLE_LENGTH}
          required
        />
      </div>
      <div className="form-group">
        <div className="open-pr-edit-description-head">
          <label htmlFor={`${id}-description`}>Description</label>
          <div className="open-pr-edit-tabs" role="tablist" aria-label="Description view">
            <button
              type="button"
              role="tab"
              aria-selected={!previewing}
              className={!previewing ? "active" : undefined}
              onClick={() => setPreviewing(false)}
            >
              Write
            </button>
            <button
              type="button"
              role="tab"
              aria-selected={previewing}
              className={previewing ? "active" : undefined}
              onClick={() => setPreviewing(true)}
            >
              Preview
            </button>
          </div>
        </div>
        {previewing ? (
          <div className="open-pr-edit-preview" data-testid="open-pr-edit-preview">
            {draft.description.trim() ? (
              <MarkdownRenderer content={draft.description} />
            ) : (
              <p className="proposal-empty">No description</p>
            )}
          </div>
        ) : (
          <textarea
            id={`${id}-description`}
            value={draft.description}
            onChange={(e) => onChange({ ...draft, description: e.target.value })}
            maxLength={MAX_DESCRIPTION_LENGTH}
            rows={10}
          />
        )}
      </div>
    </div>
  );
}
