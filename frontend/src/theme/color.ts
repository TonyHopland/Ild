/** Colour arithmetic on `#rrggbb`, as the WCAG defines contrast. */
export const HEX_COLOR = /^#[0-9a-f]{6}$/i;

function channels(hex: string): number[] {
  return [1, 3, 5].map((at) => parseInt(hex.slice(at, at + 2), 16));
}

function toHex(values: number[]): string {
  return `#${values.map((v) => Math.round(v).toString(16).padStart(2, "0")).join("")}`;
}

/** `from` moved `amount` (0 to 1) of the way to `to`. */
export function mix(from: string, to: string, amount: number): string {
  const target = channels(to);
  return toHex(channels(from).map((v, i) => v + (target[i] - v) * amount));
}

export function alpha(hex: string, opacity: number): string {
  return `rgba(${channels(hex).join(", ")}, ${opacity})`;
}

export function luminance(hex: string): number {
  const [r, g, b] = channels(hex).map((v) => {
    const c = v / 255;
    return c <= 0.03928 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4;
  });
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

export function contrast(a: string, b: string): number {
  const [low, high] = [luminance(a), luminance(b)].sort((x, y) => x - y);
  return (high + 0.05) / (low + 0.05);
}

/** `color`, moved towards `toward` only as far as it takes to read on every one of `backgrounds`. */
export function readable(color: string, backgrounds: string[], toward: string): string {
  for (let step = 0; step <= 20; step++) {
    const candidate = mix(color, toward, step / 20);
    if (backgrounds.every((background) => contrast(candidate, background) >= 4.5)) return candidate;
  }
  return toward;
}
