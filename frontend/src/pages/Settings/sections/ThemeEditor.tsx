import { useEffect, useState } from "react";
import { setPreviewTheme } from "../../../theme/applyTheme";
import { contrastWarnings } from "../../../theme/derive";
import type { ThemeChoice } from "../../../theme/themeChoice";
import {
  COLOR_KEYS,
  COLOR_LABELS,
  PRESETS,
  presetOf,
  type ColorKey,
  type ThemeColors,
} from "../../../theme/themes";

interface Props {
  /** The saved theme the editing starts from. */
  choice: ThemeChoice;
  onSave: (choice: ThemeChoice) => void;
  onCancel: () => void;
}

/**
 * The user's own colours. What is edited is previewed on the whole app and kept nowhere until
 * saved; leaving, by Cancel or by leaving the page, shows the saved theme again.
 */
export default function ThemeEditor({ choice, onSave, onCancel }: Props) {
  const [base, setBase] = useState("colors" in choice ? choice.base : choice.preset);
  const [colors, setColors] = useState<ThemeColors>(
    "colors" in choice ? choice.colors : presetOf(choice.preset)!.colors,
  );
  const [edited, setEdited] = useState(false);

  const preset = presetOf(base)!;
  const unchanged = COLOR_KEYS.every((key) => colors[key] === preset.colors[key]);
  const result: ThemeChoice = unchanged ? { preset: base } : { preset: "custom", base, colors };
  const warnings = contrastWarnings(colors);

  useEffect(() => {
    if (edited) {
      setPreviewTheme(unchanged ? { preset: base } : { preset: "custom", base, colors });
    }
  }, [edited, unchanged, base, colors]);
  useEffect(() => () => setPreviewTheme(null), []);

  const start = (id: string) => {
    setBase(id);
    setColors(presetOf(id)!.colors);
    setEdited(true);
  };

  const change = (key: ColorKey, value: string) => {
    setColors((current) => ({ ...current, [key]: value }));
    setEdited(true);
  };

  return (
    <div className="theme-editor">
      <label className="theme-editor-base">
        Start from
        <select
          className="settings-input"
          value={base}
          onChange={(event) => start(event.target.value)}
        >
          {PRESETS.map(({ id, label }) => (
            <option key={id} value={id}>
              {label}
            </option>
          ))}
        </select>
      </label>
      <div className="theme-editor-colors">
        {COLOR_KEYS.map((key) => (
          <label key={key}>
            <input
              type="color"
              value={colors[key]}
              onChange={(event) => change(key, event.target.value)}
            />
            {COLOR_LABELS[key]}
          </label>
        ))}
      </div>
      {warnings.length > 0 && (
        <ul className="theme-editor-warnings" role="alert">
          {warnings.map((warning) => (
            <li key={warning}>{warning}</li>
          ))}
        </ul>
      )}
      <div className="theme-editor-actions">
        <button type="button" className="btn btn-sm btn-primary" onClick={() => onSave(result)}>
          Save
        </button>
        <button type="button" className="btn btn-sm btn-secondary" onClick={onCancel}>
          Cancel
        </button>
        <button
          type="button"
          className="btn btn-sm btn-ghost"
          onClick={() => start(base)}
          disabled={unchanged}
        >
          Reset to {preset.label}
        </button>
      </div>
    </div>
  );
}
