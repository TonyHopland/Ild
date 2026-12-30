/**
 * The built-in themes. Each is eight main colours; every other colour is derived from them
 * (derive.ts). The default theme is tokens.css itself and overrides nothing.
 */
export const COLOR_KEYS = [
  "bg",
  "surface",
  "text",
  "accent",
  "attention",
  "danger",
  "success",
  "info",
] as const;

export type ColorKey = (typeof COLOR_KEYS)[number];
export type ThemeColors = Record<ColorKey, string>;

export const COLOR_LABELS: Record<ColorKey, string> = {
  bg: "Background",
  surface: "Surface",
  text: "Text",
  accent: "Accent",
  attention: "Attention",
  danger: "Danger",
  success: "Success",
  info: "Info",
};

export interface Preset {
  id: string;
  label: string;
  colors: ThemeColors;
}

export const DEFAULT_PRESET_ID = "default";

export const PRESETS: Preset[] = [
  {
    id: DEFAULT_PRESET_ID,
    label: "Default",
    colors: {
      bg: "#13131c",
      surface: "#1c1c2a",
      text: "#e6e6f0",
      accent: "#5e61ea",
      attention: "#f59e0b",
      danger: "#ef4444",
      success: "#22c55e",
      info: "#60a5fa",
    },
  },
  {
    id: "midnight",
    label: "Midnight",
    colors: {
      bg: "#070b14",
      surface: "#0f1626",
      text: "#e3e9f6",
      accent: "#2f6bd8",
      attention: "#f5a524",
      danger: "#f05252",
      success: "#2fbf71",
      info: "#5cb3f5",
    },
  },
  {
    id: "forest",
    label: "Forest",
    colors: {
      bg: "#0e1612",
      surface: "#17221c",
      text: "#e4eee7",
      accent: "#1f7a58",
      attention: "#e8a62c",
      danger: "#ee5d52",
      success: "#4cc265",
      info: "#63b3d8",
    },
  },
  {
    id: "graphite",
    label: "Graphite",
    colors: {
      bg: "#121212",
      surface: "#1d1d1d",
      text: "#ececec",
      accent: "#5563c9",
      attention: "#eda220",
      danger: "#ec5050",
      success: "#35bd66",
      info: "#66a8f0",
    },
  },
  {
    id: "light",
    label: "Light",
    colors: {
      bg: "#f3f4f8",
      surface: "#ffffff",
      text: "#1c1d29",
      accent: "#4f46e5",
      attention: "#b45309",
      danger: "#c62828",
      success: "#15803d",
      info: "#1d4ed8",
    },
  },
];

export function presetOf(id: string): Preset | undefined {
  return PRESETS.find((preset) => preset.id === id);
}

/** The colours that tell things apart rather than follow the main ones, for a light background. A
    dark one keeps those of tokens.css. */
export const LIGHT_CATEGORIES: Record<string, string> = {
  "violet-text": "#6d28d9",
  "violet-soft": "#ede9fe",
  "violet-border": "#a78bfa",
  handle: "#8e90a3",
  "handle-border": "#5d5f73",
  "node-text": "#1c1d29",
  "node-group": "#8d93bd",
  "node-start-bg": "#d1fae5",
  "node-start-border": "#047857",
  "node-cmd-bg": "#e0e7ff",
  "node-cmd-border": "#4f46e5",
  "node-ai-bg": "#fef3c7",
  "node-ai-border": "#b45309",
  "node-human-bg": "#f3e8ff",
  "node-human-border": "#7e22ce",
  "node-prompt-bg": "#e0f2fe",
  "node-prompt-border": "#0369a1",
  "node-set-variable-bg": "#ecfccb",
  "node-set-variable-border": "#4d7c0f",
  "node-check-bg": "#dcfce7",
  "node-check-border": "#15803d",
  "node-pr-bg": "#dbeafe",
  "node-pr-border": "#1d4ed8",
  "node-condition-bg": "#ccfbf1",
  "node-condition-border": "#0f766e",
  "node-cleanup-bg": "#ffe4e6",
  "node-cleanup-border": "#be123c",
  "edge-success": "#047857",
  "edge-failure": "#c62828",
  "edge-custom": "#b45309",
  "chart-cost": "#0f766e",
  "syntax-comment": "#5b6178",
  "syntax-keyword": "#7c3aed",
  "syntax-string": "#166534",
  "syntax-number": "#9a3412",
  "syntax-title": "#1d4ed8",
  "syntax-variable": "#854d0e",
  "syntax-type": "#0f766e",
  "syntax-meta": "#4338ca",
  "syntax-deletion": "#b91c1c",
  "diff-add-word-text": "#052e16",
  "diff-del-word-text": "#450a0a",
  "terminal-black": "#1c1d29",
  "terminal-red": "#b91c1c",
  "terminal-green": "#166534",
  "terminal-yellow": "#854d0e",
  "terminal-blue": "#1d4ed8",
  "terminal-magenta": "#86198f",
  "terminal-cyan": "#0e7490",
  "terminal-white": "#52546a",
  "terminal-bright-black": "#5d5f73",
  "terminal-bright-red": "#c62828",
  "terminal-bright-green": "#15803d",
  "terminal-bright-yellow": "#a16207",
  "terminal-bright-blue": "#2563eb",
  "terminal-bright-magenta": "#a21caf",
  "terminal-bright-cyan": "#0f766e",
  "terminal-bright-white": "#3a3c4e",
};
