import { FormEvent, useEffect, useState } from "react";
import { settingsService } from "../../../services/auth";
import type { CommitIdentitySetting } from "../../../types";
import { errorMessage } from "../../../utils/errorMessage";
import { SettingRow } from "../controls";

/** What agents commit under, where the repository's remote provider does not say. */
export default function CommitIdentitySettings() {
  const [fallback, setFallback] = useState<CommitIdentitySetting["fallback"] | null>(null);
  const [name, setName] = useState("");
  const [email, setEmail] = useState("");
  const [saving, setSaving] = useState(false);
  const [saved, setSaved] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const show = (read: CommitIdentitySetting) => {
    setName(read.name);
    setEmail(read.email);
    setFallback(read.fallback);
  };

  useEffect(() => {
    let active = true;
    settingsService
      .getCommitIdentity()
      .then((read) => active && show(read))
      .catch(
        (e: unknown) =>
          active && setError(errorMessage(e, "The commit identity could not be read.")),
      );
    return () => {
      active = false;
    };
  }, []);

  // Saved together on a button: one field alone is refused.
  const save = async (e: FormEvent) => {
    e.preventDefault();
    setSaving(true);
    setSaved(false);
    setError(null);
    try {
      show(await settingsService.saveCommitIdentity(name, email));
      setSaved(true);
    } catch (e) {
      setError(errorMessage(e, "Failed to save."));
    } finally {
      setSaving(false);
    }
  };

  const edit = (set: (value: string) => void) => (value: string) => {
    set(value);
    setSaved(false);
  };

  return (
    <form className="settings-card" onSubmit={(e) => void save(e)}>
      <div className="settings-card-header">
        <h3 className="settings-card-title">Commit identity</h3>
        <button type="submit" className="btn btn-primary" disabled={saving || !fallback}>
          {saving ? "Saving..." : "Save"}
        </button>
      </div>
      <p className="settings-card-note">
        The author and committer of agents&apos; commits. A remote provider can set its own. Leave
        both empty for the identity shown in grey.
      </p>
      {error && (
        <div className="settings-error" role="alert">
          {error}
        </div>
      )}
      {saved && (
        <div className="settings-success" role="status">
          Saved. It applies to run containers made from now on.
        </div>
      )}
      <SettingRow label="Commit name" htmlFor="commitName">
        <input
          id="commitName"
          type="text"
          className="settings-input"
          placeholder={fallback?.name}
          value={name}
          disabled={!fallback}
          onChange={(e) => edit(setName)(e.target.value)}
        />
      </SettingRow>
      <SettingRow label="Commit email" htmlFor="commitEmail">
        <input
          id="commitEmail"
          type="text"
          className="settings-input"
          placeholder={fallback?.email}
          value={email}
          disabled={!fallback}
          onChange={(e) => edit(setEmail)(e.target.value)}
        />
      </SettingRow>
    </form>
  );
}
