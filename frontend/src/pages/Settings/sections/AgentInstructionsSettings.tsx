import { useEffect, useState } from "react";
import { AgentInstructionSettingKeys, settingsService } from "../../../services/auth";
import { errorMessage } from "../../../utils/errorMessage";

const MaxLength = 500;

const FIELDS = [
  {
    key: AgentInstructionSettingKeys.CreateWorkItem,
    label: "Creating a work item",
    use: "Added to the description of the tool create_workitem.",
    example: "Always set a branch name in the form feature/<short-name>.",
  },
  {
    key: AgentInstructionSettingKeys.UpdateWorkItem,
    label: "Changing a work item",
    use: "Added to the description of the tool update_workitem.",
    example: "Keep the original description and add changes below it.",
  },
  {
    key: AgentInstructionSettingKeys.Comment,
    label: "Commenting on a pull request or an issue",
    use: "Added to the descriptions of the tools comment_on_pr, reply_to_pr_review_comment and comment_on_issue.",
    example: "Write comments in English, in at most three sentences.",
  },
  {
    key: AgentInstructionSettingKeys.ChatTitle,
    label: "Naming a chat",
    use: "Added to the prompt that writes a chat's title, when smart chat titles are on.",
    example: "Start the title with a verb, such as Fix or Add.",
  },
];

function InstructionField({ settingKey, label, use, example }: InstructionFieldProps) {
  // Null until read, so that an unread text is never saved over with what the box shows.
  const [saved, setSaved] = useState<string | null>(null);
  const [draft, setDraft] = useState("");
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    let cancelled = false;
    void settingsService
      .get(settingKey)
      .then((s) => {
        if (cancelled) return;
        setSaved(s.value);
        setDraft(s.value);
      })
      .catch((err: unknown) => {
        if (cancelled) return;
        setError(`Could not load: ${errorMessage(err, "request failed")}`);
      });
    return () => {
      cancelled = true;
    };
  }, [settingKey]);

  const save = async () => {
    const sent = draft;
    setError(null);
    setSaving(true);
    try {
      const stored = await settingsService.put(settingKey, sent);
      setSaved(stored.value);
      // Edited again while saving: the newer draft stays.
      setDraft((current) => (current === sent ? stored.value : current));
    } catch (err) {
      setError(errorMessage(err, "Failed to save."));
    } finally {
      setSaving(false);
    }
  };

  return (
    <div className="settings-instruction">
      <label className="settings-row-label" htmlFor={settingKey}>
        {label}
      </label>
      <p className="settings-row-help" id={`${settingKey}-use`}>
        {use}
      </p>
      <textarea
        id={settingKey}
        aria-describedby={`${settingKey}-use`}
        className="settings-input"
        rows={3}
        maxLength={MaxLength}
        placeholder={`Example: ${example}`}
        value={draft}
        disabled={saved === null}
        onChange={(e) => setDraft(e.target.value)}
      />
      <div className="settings-instruction-footer">
        <span className="settings-row-help">
          {draft.length} / {MaxLength}
        </span>
        {error && (
          <span className="settings-error" role="alert">
            {error}
          </span>
        )}
        <button
          type="button"
          className="btn btn-primary"
          aria-label={`Save: ${label}`}
          onClick={() => void save()}
          disabled={saved === null || saving || draft === saved}
        >
          Save
        </button>
      </div>
    </div>
  );
}

interface InstructionFieldProps {
  settingKey: string;
  label: string;
  use: string;
  example: string;
}

/** The operator's texts about single tasks, each added where an agent does its task. */
export default function AgentInstructionsSettings() {
  return (
    <>
      <div className="settings-pane-header">
        <h2>Agent instructions</h2>
        <p>
          How your team wants common ILD tasks done. Each text is added to ILD&apos;s own; an empty
          one adds nothing. A change is used the next time an agent reads its tools. Agents are
          asked to follow these texts; ILD does not enforce them.
        </p>
      </div>
      <section className="settings-card">
        {FIELDS.map((f) => (
          <InstructionField
            key={f.key}
            settingKey={f.key}
            label={f.label}
            use={f.use}
            example={f.example}
          />
        ))}
      </section>
    </>
  );
}
