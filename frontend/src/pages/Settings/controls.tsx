import { useEffect, useRef, useState } from "react";
import { settingsService } from "../../services/auth";

interface SettingRowProps {
  label: React.ReactNode;
  help?: React.ReactNode;
  htmlFor?: string;
  children?: React.ReactNode;
}

/** A labelled setting: copy on the left, whatever changes it on the right. */
export function SettingRow({ label, help, htmlFor, children }: SettingRowProps) {
  return (
    <div className="settings-row">
      <div className="settings-row-copy">
        <label className="settings-row-label" htmlFor={htmlFor}>
          {label}
        </label>
        {help && <p className="settings-row-help">{help}</p>}
      </div>
      {children && <div className="settings-row-control">{children}</div>}
    </div>
  );
}

interface SwitchProps {
  checked: boolean;
  onChange: (checked: boolean) => void;
  label: string;
  disabled?: boolean;
}

export function Switch({ checked, onChange, label, disabled = false }: SwitchProps) {
  return (
    <span className="settings-switch">
      <input
        type="checkbox"
        checked={checked}
        aria-label={label}
        disabled={disabled}
        onChange={(e) => onChange(e.target.checked)}
      />
      <span className="settings-switch-track" />
    </span>
  );
}

interface SegmentedProps<T extends string> {
  /** `null` presses nothing, for a choice that has not been made yet. */
  value: T | null;
  options: { value: T; label: string; disabled?: boolean }[];
  onChange: (value: T) => void;
  label: string;
}

export function Segmented<T extends string>({
  value,
  options,
  onChange,
  label,
}: SegmentedProps<T>) {
  return (
    <div className="settings-segmented" role="group" aria-label={label}>
      {options.map((option) => (
        <button
          key={option.value}
          type="button"
          aria-pressed={value === option.value}
          disabled={option.disabled}
          onClick={() => onChange(option.value)}
        >
          {option.label}
        </button>
      ))}
    </div>
  );
}

interface ToggleSettingFieldProps {
  /** The app-setting key this switch reads and writes. */
  settingKey: string;
  label: string;
  /** Help text beside the switch. */
  children?: React.ReactNode;
  /** Told when a save lands. */
  onSaved?: () => void;
}

/**
 * One boolean app setting, saved the moment it is flipped — there is nothing to
 * validate and nothing to draft, so a Save button would only be a step between
 * the user and the one bit they came to change. A save that fails puts the
 * switch back and says why, rather than leaving the page claiming a setting the
 * server never took.
 *
 * A failed save restores the last value the server confirmed; a first read that
 * lands after one of our saves succeeded is older than what is stored.
 */
export function useToggleSetting(settingKey: string, onSaved?: () => void) {
  const [checked, setChecked] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [saving, setSaving] = useState(false);
  const confirmedRef = useRef<boolean | null>(null);
  const savedRef = useRef(false);
  const savingRef = useRef(false);

  useEffect(() => {
    let cancelled = false;
    confirmedRef.current = null;
    savedRef.current = false;
    const current = () => !cancelled && !savedRef.current;
    void settingsService
      .get(settingKey)
      // Case-insensitive because the API validates with bool.TryParse: a value
      // written as "True" is on to every backend reader, and a switch showing it
      // off would be the only thing in the system that disagrees.
      .then((s) => {
        if (!current()) return;
        confirmedRef.current = s.value.toLowerCase() === "true";
        if (!savingRef.current) setChecked(confirmedRef.current);
      })
      .catch((err: unknown) => {
        if (current()) {
          setError(
            `Could not load this setting: ${err instanceof Error ? err.message : "request failed"}`,
          );
        }
      });
    return () => {
      cancelled = true;
    };
  }, [settingKey]);

  const save = async (next: boolean) => {
    if (savingRef.current) return;
    savingRef.current = true;
    setChecked(next);
    setError(null);
    setSaving(true);
    try {
      await settingsService.put(settingKey, next ? "true" : "false");
      confirmedRef.current = next;
      savedRef.current = true;
      setError(null);
      onSaved?.();
    } catch (err) {
      setChecked(confirmedRef.current ?? false);
      setError(err instanceof Error ? err.message : "Failed to save.");
    } finally {
      savingRef.current = false;
      setSaving(false);
    }
  };

  return { checked, error, saving, save };
}

/** A switch for one boolean app setting; see {@link useToggleSetting}. */
export function ToggleSettingField({
  settingKey,
  label,
  children,
  onSaved,
}: ToggleSettingFieldProps) {
  const { checked, error, saving, save } = useToggleSetting(settingKey, onSaved);

  return (
    <SettingRow
      label={label}
      help={
        <>
          {children}
          {error && (
            <span className="settings-error" role="alert">
              {" "}
              {error}
            </span>
          )}
        </>
      }
    >
      <Switch checked={checked} onChange={(v) => void save(v)} label={label} disabled={saving} />
    </SettingRow>
  );
}

interface NumericSettingFieldProps {
  /** The app-setting key this field reads and writes. Also the input's id. */
  settingKey: string;
  label: string;
  min: number;
  max: number;
  /** Shown while the current value is still being fetched, or if it cannot be. */
  fallback: number;
  /** Replaces `min` in the range message, e.g. `"0 (disabled)"`. */
  minLabel?: string;
  /** Unit shown after the input, e.g. `days`. */
  unit?: string;
  /** Help text beside the field. */
  children?: React.ReactNode;
  disabled?: boolean;
  /** Told when a save lands. */
  onSaved?: () => void;
}

/**
 * One integer app setting: shows its current value, refuses one outside the
 * allowed range before going near the server, and reports whatever the save
 * said. The draft, the error and the in-flight flag are its own because nothing
 * outside the field reads them — a page renders several of these and holds no
 * state for any of them.
 */
export function NumericSettingField({
  settingKey,
  label,
  min,
  max,
  fallback,
  minLabel,
  unit,
  children,
  disabled = false,
  onSaved,
}: NumericSettingFieldProps) {
  const [saved, setSaved] = useState<number>(fallback);
  const [draft, setDraft] = useState<string>(String(fallback));
  const [error, setError] = useState<string | null>(null);
  const [saving, setSaving] = useState(false);
  // "Saved" shows for a moment after a change lands, then goes.
  const [justSaved, setJustSaved] = useState(false);
  useEffect(() => {
    if (!justSaved) return;
    const t = setTimeout(() => setJustSaved(false), 2000);
    return () => clearTimeout(t);
  }, [justSaved]);
  // A first read still on its way is the stored value until a save of ours lands,
  // after which it is older than what is stored; it fills the box only while the
  // user has not typed in it.
  const editedRef = useRef(false);
  const savedRef = useRef(false);

  useEffect(() => {
    let cancelled = false;
    editedRef.current = false;
    savedRef.current = false;
    void settingsService
      .get(settingKey)
      .then((s) => {
        const n = parseInt(s.value, 10);
        if (cancelled || savedRef.current || Number.isNaN(n)) return;
        setSaved(n);
        if (!editedRef.current) setDraft(String(n));
      })
      // Unreachable API: leave the default showing rather than an empty box.
      .catch(() => {});
    return () => {
      cancelled = true;
    };
  }, [settingKey]);

  // Saves as the user finishes with the field (leaving it, or Enter), like every
  // other setting; nothing is sent while the box still holds what is stored.
  // A ref, not the state: Enter and the blur that may follow in the same tick
  // would both see a saving flag that has not re-rendered yet, and send twice.
  const savingRef = useRef(false);
  const save = async () => {
    if (savingRef.current || draft === String(saved)) return;
    const n = parseInt(draft, 10);
    if (Number.isNaN(n) || n < min || n > max) {
      setError(`Must be an integer between ${minLabel ?? min} and ${max}.`);
      return;
    }
    setError(null);
    savingRef.current = true;
    setSaving(true);
    try {
      await settingsService.put(settingKey, String(n));
      savedRef.current = true;
      setSaved(n);
      setJustSaved(true);
      onSaved?.();
    } catch (err) {
      setError(err instanceof Error ? err.message : "Failed to save.");
    } finally {
      savingRef.current = false;
      setSaving(false);
    }
  };

  return (
    <SettingRow
      label={label}
      htmlFor={settingKey}
      help={
        <>
          {children}
          {error && <span className="settings-error"> {error}</span>}
        </>
      }
    >
      <input
        id={settingKey}
        className="settings-input"
        type="number"
        min={min}
        max={max}
        value={draft}
        onChange={(e) => {
          editedRef.current = true;
          setDraft(e.target.value);
          setJustSaved(false);
        }}
        onBlur={() => void save()}
        onKeyDown={(e) => {
          if (e.key === "Enter") void save();
        }}
        disabled={disabled}
        // Read-only, not disabled, while saving: a disabled field drops focus.
        readOnly={saving}
        aria-busy={saving}
      />
      {unit && <span className="settings-row-help">{unit}</span>}
      <span className={`settings-saved${justSaved ? " is-shown" : ""}`} aria-live="polite">
        {justSaved ? "Saved" : ""}
      </span>
    </SettingRow>
  );
}
