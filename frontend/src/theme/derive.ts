import { alpha, contrast, luminance, mix, readable } from "./color";
import { LIGHT_CATEGORIES, type ThemeColors } from "./themes";

export type Scheme = "dark" | "light";

const WHITE = "#ffffff";
const BLACK = "#000000";
const INK = "#101018";

export function schemeOf(colors: ThemeColors): Scheme {
  return luminance(colors.bg) > 0.18 ? "light" : "dark";
}

/** The text colour that reads better on `fill`. */
function on(fill: string): string {
  return contrast(WHITE, fill) >= contrast(INK, fill) ? WHITE : INK;
}

/** Every token the eight main colours decide, by its name without the leading dashes. */
export function deriveTokens(colors: ThemeColors): Record<string, string> {
  const { bg, surface, text, accent, attention, danger, success, info } = colors;
  const light = schemeOf(colors) === "light";
  const raise = (amount: number) => mix(surface, text, light ? amount * 0.8 : amount);
  const surface3 = raise(0.09);
  const backgrounds = [bg, surface, raise(0.04), surface3];
  const tinted = (color: string, opacity: number) =>
    [surface, raise(0.04)].map((under) => mix(under, color, opacity));
  const inked = (color: string, opacity = 0.16) =>
    readable(mix(color, text, light ? 0 : 0.35), [...backgrounds, ...tinted(color, opacity)], text);
  const fill = (color: string) => readable(color, [WHITE], BLACK);

  const onAccent = on(accent);
  const deeper = onAccent === WHITE ? BLACK : WHITE;

  const tokens: Record<string, string> = {
    bg,
    surface,
    "surface-2": raise(0.04),
    "surface-3": surface3,
    "surface-hover": raise(0.13),
    "surface-sunken": mix(bg, BLACK, light ? 0.02 : 0.15),
    "surface-selected": mix(surface, accent, light ? 0.18 : 0.35),
    border: raise(0.12),
    "border-strong": raise(0.22),
    text,
    "text-2": readable(mix(text, bg, 0.24), backgrounds, text),
    "text-3": readable(mix(text, bg, 0.38), backgrounds, text),
    accent,
    "accent-hover": mix(accent, deeper, 0.1),
    "accent-strong": mix(accent, deeper, 0.12),
    "accent-soft": alpha(accent, light ? 0.12 : 0.16),
    "accent-text": inked(accent),
    "accent-pale": inked(accent),
    "on-accent": onAccent,
    "on-accent-pale": surface,
    "loop-tag-text": inked(accent),
    "on-attention": on(attention),
    "neutral-fill": fill(mix(text, bg, 0.45)),
    "warning-fill": fill(attention),
    "tint-hover": alpha(text, 0.04),
    scrim: light ? alpha("#1c1d29", 0.4) : alpha("#05050c", 0.6),
    "shadow-color": light ? alpha("#1c1d29", 0.16) : alpha(BLACK, 0.45),
    "terminal-bg": mix(bg, light ? WHITE : BLACK, light ? 0.6 : 0.2),
    "terminal-fg": text,
    "terminal-cursor": text,
    "terminal-selection": `${accent}55`,
  };
  for (const [name, color] of Object.entries({ attention, danger, success, info })) {
    tokens[name] = color;
    tokens[`${name}-text`] = inked(color);
    tokens[`${name}-soft`] = alpha(color, light ? 0.1 : 0.14);
    tokens[`${name}-border`] = alpha(color, 0.5);
    if (name === "danger" || name === "success" || name === "info") {
      tokens[`${name}-fill`] = fill(color);
    }
  }
  return light ? { ...tokens, ...LIGHT_CATEGORIES } : tokens;
}

/** What the user should be told is hard to read in colours of their choosing. */
export function contrastWarnings(colors: ThemeColors): string[] {
  const tokens = deriveTokens(colors);
  const pairs: [string, string, string][] = [
    ["Text on the background", tokens.text, colors.bg],
    ["Text on surfaces", tokens.text, tokens["surface-3"]],
    ["Secondary text on surfaces", tokens["text-3"], tokens["surface-3"]],
    ["Text on accent buttons", tokens["on-accent"], colors.accent],
  ];
  return pairs.flatMap(([what, foreground, background]) => {
    const ratio = contrast(foreground, background);
    return ratio < 4.5 ? [`${what} is hard to read (${ratio.toFixed(1)}:1, aim for 4.5:1).`] : [];
  });
}
