import { useEffect, useState } from "react";
import RelativeTime from "../../../components/RelativeTime";
import { instanceService } from "../../../services/instance";
import type { InstanceInfo } from "../../../types";
import { errorMessage } from "../../../utils/errorMessage";
import { SettingRow } from "../controls";

/** The name this ILD has on every ILD that shares its board. */
export default function InstanceSettings() {
  const [instance, setInstance] = useState<InstanceInfo | null>(null);
  const [draft, setDraft] = useState("");
  const [error, setError] = useState<string | null>(null);
  const [saving, setSaving] = useState(false);

  const show = (read: InstanceInfo) => {
    setInstance(read);
    setDraft(read.name);
  };

  useEffect(() => {
    let active = true;
    instanceService
      .get()
      .then((read) => active && show(read))
      .catch((e: unknown) => active && setError(errorMessage(e, "The name could not be read.")));
    return () => {
      active = false;
    };
  }, []);

  const save = async () => {
    if (saving || !instance || draft === instance.name) return;
    setSaving(true);
    setError(null);
    try {
      show(await instanceService.rename(draft));
    } catch (e) {
      setError(errorMessage(e, "Failed to save."));
    } finally {
      setSaving(false);
    }
  };

  const fixed = instance?.nameFromEnvironment ?? false;
  const twin = instance?.sameName[0];
  return (
    <section className="settings-card">
      <div className="settings-card-header">
        <h3 className="settings-card-title">This ILD</h3>
      </div>
      <SettingRow
        label="Name"
        htmlFor="ildName"
        help={
          <>
            {instance?.hasOthers &&
              "Other ILDs on the same WorkItem Server show it on the work items this one holds. "}
            {fixed ? (
              <>
                It is set by <code>ILD_INSTANCE_NAME</code>, so it cannot be changed here.
              </>
            ) : (
              "Leave it empty for the default."
            )}
            {error && (
              <span className="settings-error" role="alert">
                {" "}
                {error}
              </span>
            )}
          </>
        }
      >
        <input
          id="ildName"
          type="text"
          className="settings-input"
          maxLength={100}
          value={draft}
          disabled={!instance}
          readOnly={fixed || saving}
          aria-busy={saving}
          onChange={(e) => setDraft(e.target.value)}
          onBlur={() => void save()}
          onKeyDown={(e) => {
            if (e.key === "Enter") void save();
          }}
        />
      </SettingRow>
      {twin && (
        <p className="settings-error" role="alert">
          Another ILD is also called {twin.name}, last seen <RelativeTime at={twin.lastSeenAt} />.
          Give one of them another name to tell them apart.
        </p>
      )}
    </section>
  );
}
