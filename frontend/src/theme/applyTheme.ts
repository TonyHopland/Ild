import { parseTheme, themeOf, type ThemeChoice } from "./themeChoice";

/**
 * Puts a theme on the page. The saved one is kept in the browser with its variables, which the
 * script in index.html applies before the first paint; a preview is shown over it and never kept.
 */
export const THEME_CACHE_KEY = "ild.theme";

const listeners = new Set<() => void>();
let saved: ThemeChoice = parseTheme(undefined);
let preview: ThemeChoice | null = null;
let applied: string[] = [];

function show() {
  const { scheme, vars } = themeOf(preview ?? saved);
  const root = document.documentElement;
  // The script in index.html may have set variables this module has not seen.
  for (const name of [...applied, ...Array.from(root.style)]) {
    if (name.startsWith("--") && !(name in vars)) root.style.removeProperty(name);
  }
  for (const [name, value] of Object.entries(vars)) root.style.setProperty(name, value);
  root.style.colorScheme = scheme;
  applied = Object.keys(vars);
  for (const listener of listeners) listener();
}

/** Called after every change of the colours on the page, for what cannot read CSS variables. */
export function onThemeChange(listener: () => void): () => void {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

/** The user's stored value: applied, and cached for the next load. */
export function setSavedTheme(stored: string | undefined): void {
  saved = parseTheme(stored);
  try {
    if (stored === undefined) localStorage.removeItem(THEME_CACHE_KEY);
    else {
      localStorage.setItem(THEME_CACHE_KEY, JSON.stringify({ value: stored, ...themeOf(saved) }));
    }
  } catch {
    // Without storage the next load starts from the default theme.
  }
  show();
}

export function setPreviewTheme(choice: ThemeChoice | null): void {
  preview = choice;
  show();
}

/** Applies the cached choice, recomputed so an upgrade cannot leave old colours behind. */
export function applyCachedTheme(): void {
  let value: unknown;
  try {
    value = JSON.parse(localStorage.getItem(THEME_CACHE_KEY) ?? "null")?.value;
  } catch {
    value = undefined;
  }
  saved = parseTheme(typeof value === "string" ? value : undefined);
  show();
}
