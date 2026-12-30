import { useState } from "react";
import { PRESETS, presetOf, type ThemeColors } from "../../../theme/themes";
import { parseTheme, serializeTheme, type ThemeChoice } from "../../../theme/themeChoice";
import {
  PreferenceKeys,
  setPreference,
  usePreference,
  usePreferencesRead,
} from "../../../utils/userPreferences";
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
  // After a failed read the page shows the cached theme and the user's stored one is unknown:
  // nothing to mark as chosen, and nothing a save should overwrite.
  const read = usePreferencesRead();
  const choice = parseTheme(usePreference(PreferenceKeys.Theme));
  const custom = "colors" in choice ? choice : null;
  const [editing, setEditing] = useState(false);

  if (!read) {
    return (
      <section className="settings-card">
        <div className="settings-card-header">
          <h3 className="settings-card-title">Appearance</h3>
        </div>
        <p className="settings-card-note">
          Your preferences could not be read. Reload the page to change the theme.
        </p>
      </section>
    );
  }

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
            <button
              type="button"
              className="theme-option"
              aria-pressed="true"
              onClick={() => setEditing(true)}
            >
              <Swatch colors={custom.colors} />
              Custom ({presetOf(custom.base)!.label})
            </button>
          )}
        </div>
      )}
    </section>
  );
}
