import { HEX_COLOR } from "./color";
import { deriveTokens, schemeOf, type Scheme } from "./derive";
import { COLOR_KEYS, DEFAULT_PRESET_ID, presetOf, type ThemeColors } from "./themes";

/** What the user chose: a built-in theme, or their own colours and the theme they started from. */
export type ThemeChoice =
  | { preset: string }
  | { preset: "custom"; base: string; colors: ThemeColors };

export const DEFAULT_CHOICE: ThemeChoice = { preset: DEFAULT_PRESET_ID };

const VERSION = 1;

export function serializeTheme(choice: ThemeChoice): string {
  return JSON.stringify({ v: VERSION, ...choice });
}

function hasExactly(value: unknown, keys: readonly string[]): value is Record<string, unknown> {
  return (
    typeof value === "object" &&
    value !== null &&
    Object.keys(value).length === keys.length &&
    keys.every((key) => Object.keys(value).includes(key))
  );
}

/** The stored choice; the default theme for none, and for one that is invalid or outdated. */
export function parseTheme(stored: string | undefined): ThemeChoice {
  let value: unknown;
  try {
    value = JSON.parse(stored ?? "");
  } catch {
    return DEFAULT_CHOICE;
  }
  if (hasExactly(value, ["v", "preset"]) && value.v === VERSION) {
    const { preset } = value;
    return typeof preset === "string" && presetOf(preset) ? { preset } : DEFAULT_CHOICE;
  }
  if (!hasExactly(value, ["v", "preset", "base", "colors"])) return DEFAULT_CHOICE;
  const { v, preset, base, colors } = value;
  const valid =
    v === VERSION &&
    preset === "custom" &&
    typeof base === "string" &&
    presetOf(base) !== undefined &&
    hasExactly(colors, COLOR_KEYS) &&
    COLOR_KEYS.every((key) => typeof colors[key] === "string" && HEX_COLOR.test(colors[key]));
  return valid ? { preset: "custom", base, colors: colors as ThemeColors } : DEFAULT_CHOICE;
}

export interface Theme {
  scheme: Scheme;
  /** CSS variables set over tokens.css. */
  vars: Record<string, string>;
}

export function themeOf(choice: ThemeChoice): Theme {
  if (choice.preset === DEFAULT_PRESET_ID) return { scheme: "dark", vars: {} };
  const colors = "colors" in choice ? choice.colors : presetOf(choice.preset)!.colors;
  return {
    scheme: schemeOf(colors),
    vars: Object.fromEntries(
      Object.entries(deriveTokens(colors)).map(([name, value]) => [`--${name}`, value]),
    ),
  };
}
