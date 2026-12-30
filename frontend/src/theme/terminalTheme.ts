import type { ITheme } from "@xterm/xterm";

const ANSI = ["black", "red", "green", "yellow", "blue", "magenta", "cyan", "white"] as const;

/** The page's terminal colours, which xterm takes as values. */
export function terminalTheme(): ITheme {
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
