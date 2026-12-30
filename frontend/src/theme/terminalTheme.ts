import type { ITheme, Terminal } from "@xterm/xterm";
import { onThemeChange } from "./applyTheme";

const ANSI = ["black", "red", "green", "yellow", "blue", "magenta", "cyan", "white"] as const;

function terminalTheme(): ITheme {
  const styles = getComputedStyle(document.documentElement);
  const token = (name: string) => styles.getPropertyValue(`--terminal-${name}`).trim() || undefined;
  const theme: ITheme = {
    background: token("bg"),
    foreground: token("fg"),
    cursor: token("cursor"),
    cursorAccent: token("bg"),
    selectionBackground: token("selection"),
  };
  for (const color of ANSI) {
    theme[color] = token(color);
    theme[
      `bright${color[0].toUpperCase()}${color.slice(1)}` as `bright${Capitalize<typeof color>}`
    ] = token(`bright-${color}`);
  }
  return theme;
}

/** Gives a terminal the page's colours and keeps them current; returns the unsubscribe. */
export function followTerminalTheme(term: Terminal): () => void {
  const apply = () => {
    term.options.theme = terminalTheme();
    // A program's own colours are picked for a dark screen; lift what a light one would lose.
    term.options.minimumContrastRatio =
      document.documentElement.style.colorScheme === "light" ? 4.5 : 1;
  };
  apply();
  return onThemeChange(apply);
}
