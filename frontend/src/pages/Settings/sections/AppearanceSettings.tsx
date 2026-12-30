import { useState } from "react";
import { PRESETS, presetOf, type ThemeColors } from "../../../theme/themes";
import { parseTheme, serializeTheme, type ThemeChoice } from "../../../theme/themeChoice";
import { PreferenceKeys, setPreference, usePreference } from "../../../utils/userPreferences";
import ThemeEditor from "./ThemeEditor";

/** A small picture of a theme: its background, surface, accent and text. */
function Swatch({ colors }: { colors: ThemeColors }) {
  return (
    <span className="theme-swatch" style={{ background: colors.bg }} aria-hidden="true">
      <span style={{ background: colors.surface }} />
      <span style={{ background: colors.accent }} />
      <span style={{ background: colors.text }} />
    </span>
  );
}

const save = (choice: ThemeChoice) => setPreference(PreferenceKeys.Theme, serializeTheme(choice));

/** The theme of the whole app, a preference like any other. */
export default function AppearanceSettings() {
  const choice = parseTheme(usePreference(PreferenceKeys.Theme));
  const custom = "colors" in choice ? choice : null;
  const [editing, setEditing] = useState(false);

  return (
    <section className="settings-card">
      <div className="settings-card-header">
        <h3 className="settings-card-title">Appearance</h3>
        {!editing && (
          <button
            type="button"
            className="btn btn-sm btn-secondary"
            onClick={() => setEditing(true)}
          >
            Customize colours
          </button>
        )}
      </div>
      {editing ? (
        <ThemeEditor
          choice={choice}
          onSave={(result) => {
            save(result);
            setEditing(false);
          }}
          onCancel={() => setEditing(false)}
        />
      ) : (
        <div className="theme-picker" role="group" aria-label="Theme">
          {PRESETS.map((preset) => (
            <button
              key={preset.id}
              type="button"
              className="theme-option"
              aria-pressed={choice.preset === preset.id}
              onClick={() => save({ preset: preset.id })}
            >
              <Swatch colors={preset.colors} />
              {preset.label}
            </button>
          ))}
          {custom && (
            <button type="button" className="theme-option" aria-pressed="true">
              <Swatch colors={custom.colors} />
              Custom ({presetOf(custom.base)!.label})
            </button>
          )}
        </div>
      )}
    </section>
  );
}
