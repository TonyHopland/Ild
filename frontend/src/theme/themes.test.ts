import { describe, expect, test } from "vite-plus/test";
import css from "../tokens.css?raw";
import { contrast, mix } from "./color";
import { parseTheme, serializeTheme, themeOf, DEFAULT_CHOICE } from "./themeChoice";
import { contrastWarnings } from "./derive";
import { COLOR_KEYS, LIGHT_CATEGORIES, PRESETS, presetOf } from "./themes";

const defaults = Object.fromEntries(
  [...css.matchAll(/(--[a-z0-9-]+):\s*([^;]+);/g)].map(([, name, value]) => [name, value.trim()]),
);

type Rgba = [string, number];

function parse(value: string): Rgba {
  const rgba = /rgba\((\d+), (\d+), (\d+), ([\d.]+)\)/.exec(value);
  if (rgba) {
    const hex = rgba.slice(1, 4).map((v) => Number(v).toString(16).padStart(2, "0"));
    return [`#${hex.join("")}`, Number(rgba[4])];
  }
  const short = /^#(\w)(\w)(\w)$/.exec(value);
  return [short ? `#${short[1]}${short[1]}${short[2]}${short[2]}${short[3]}${short[3]}` : value, 1];
}

const SURFACES = ["bg", "surface", "surface-2", "surface-3", "surface-sunken"];
/** Text and fill pairs drawn across rules, each at least 4.5:1 in every built-in theme. */
const PAIRS: [string, string[]][] = [
  ["text", [...SURFACES, "surface-hover", "surface-selected"]],
  ["text-2", [...SURFACES, "surface-hover"]],
  ["text-3", SURFACES],
  ["accent-text", [...SURFACES, "accent-soft"]],
  ["on-accent", ["accent", "accent-hover", "accent-strong"]],
  ["on-accent-pale", ["accent-pale"]],
  ["on-attention", ["attention"]],
  [
    "on-fill",
    ["neutral", "danger", "success", "info", "violet", "warning"].map((t) => `${t}-fill`),
  ],
  ...["attention", "danger", "success", "info", "violet"].map((tone): [string, string[]] => [
    `${tone}-text`,
    [...SURFACES.slice(0, 3), `${tone}-soft`],
  ]),
  ...[
    "comment",
    "keyword",
    "string",
    "number",
    "title",
    "variable",
    "type",
    "meta",
    "deletion",
  ].map((t): [string, string[]] => [`syntax-${t}`, ["surface", "surface-sunken"]]),
  [
    "node-text",
    Object.keys(defaults)
      .filter((name) => /^--node-.*-bg$/.test(name))
      .map((name) => name.slice(2)),
  ],
  ["terminal-fg", ["terminal-bg"]],
];

describe.each(PRESETS)("the $label theme", (preset) => {
  const vars = { ...defaults, ...themeOf({ preset: preset.id }).vars };

  test("keeps every text colour readable", () => {
    const unreadable = PAIRS.flatMap(([text, fills]) =>
      fills.flatMap((fill) => {
        const [color, opacity] = parse(vars[`--${fill}`]);
        // A soft fill is read over the surfaces it sits on.
        const unders = opacity < 1 ? ["surface", "surface-2"] : ["surface"];
        return unders.flatMap((under) => {
          const background = mix(vars[`--${under}`], color, opacity);
          const ratio = contrast(parse(vars[`--${text}`])[0], background);
          return ratio < 4.5 ? [`${text} on ${fill} (${under}) ${ratio.toFixed(2)}`] : [];
        });
      }),
    );

    expect(unreadable).toEqual([]);
  });
});

test("the default theme's colours are those of tokens.css", () => {
  const { colors } = presetOf("default")!;

  expect(Object.fromEntries(COLOR_KEYS.map((key) => [key, defaults[`--${key}`]]))).toEqual(colors);
  expect(themeOf(DEFAULT_CHOICE).vars).toEqual({});
});

test("a theme only overrides tokens that exist", () => {
  const overridden = [
    ...Object.keys(LIGHT_CATEGORIES).map((name) => `--${name}`),
    ...Object.keys(themeOf({ preset: "midnight" }).vars),
  ];

  expect(overridden.filter((name) => !(name in defaults))).toEqual([]);
});

test("a stored choice is read back, within what a preference holds", () => {
  const custom = { preset: "custom", base: "forest", colors: presetOf("forest")!.colors };

  for (const choice of [{ preset: "forest" }, custom]) {
    expect(parseTheme(serializeTheme(choice))).toEqual(choice);
    expect(serializeTheme(choice).length).toBeLessThan(4096);
  }
});

test("an invalid or outdated stored value falls back to the default theme", () => {
  const colors = presetOf("forest")!.colors;
  const custom = { v: 1, preset: "custom", base: "forest", colors };

  for (const stored of [
    undefined,
    "not json",
    "null",
    JSON.stringify({ v: 0, preset: "forest" }),
    JSON.stringify({ v: 1, preset: "no-such-theme" }),
    JSON.stringify({ v: 1, preset: "forest", extra: true }),
    JSON.stringify({ ...custom, base: "gone" }),
    JSON.stringify({ ...custom, colors: { ...colors, bg: "red" } }),
    JSON.stringify({ ...custom, colors: { ...colors, bg: "url(//example.com)" } }),
    JSON.stringify({ ...custom, colors: { ...colors, extra: "#000000" } }),
    JSON.stringify({ ...custom, colors: { bg: "#000000" } }),
  ]) {
    expect(parseTheme(stored), String(stored)).toEqual(DEFAULT_CHOICE);
  }
});

test("colours that are hard to read are warned about", () => {
  const { colors } = presetOf("default")!;

  expect(contrastWarnings(colors)).toEqual([]);
  expect(contrastWarnings({ ...colors, text: "#33333f" })[0]).toMatch(/hard to read/);
});

test.each(PRESETS)("the $label theme keeps text on mixed fills readable", (preset) => {
  const vars = { ...defaults, ...themeOf({ preset: preset.id }).vars };
  const ratio = (text: string, fill: string) => contrast(parse(vars[`--${text}`])[0], fill);

  for (const [tone, words] of [
    ["success", "diff-add-word-text"],
    ["danger", "diff-del-word-text"],
  ]) {
    // workitem-v2.css: a changed line is tinted 18%, and its changed words 42% over that.
    const line = mix(vars["--surface"], vars[`--${tone}`], 0.18);
    expect(ratio(words, mix(line, vars[`--${tone}`], 0.42)), words).toBeGreaterThanOrEqual(4.5);
    expect(ratio("text-2", line), `gutter on ${tone}`).toBeGreaterThanOrEqual(4.5);
  }
  // workitem-v2.css: an added line in the Code view is tinted 10% under the syntax colours.
  const added = mix(vars["--surface"], vars["--success"], 0.1);
  const onAdded = Object.keys(defaults)
    .filter((name) => name.startsWith("--syntax-"))
    .map((name) => name.slice(2));
  for (const token of ["text", "text-2", ...onAdded]) {
    expect(ratio(token, added), `${token} on an added line`).toBeGreaterThanOrEqual(4.5);
  }
  // workitem-v2.css: the turn variables button, expanded.
  const open = mix(vars["--violet-soft"], vars["--violet-text"], 0.16);
  expect(ratio("violet-text", open), "expanded violet").toBeGreaterThanOrEqual(4.5);
});

const stylesheets = import.meta.glob("../**/*.css", {
  query: "?raw",
  import: "default",
  eager: true,
}) as Record<string, string>;

type Rule = { color?: string; background?: string };

/** The tokens each selector sets as text and fill. */
function rulesOf(sheet: string): Map<string, Rule> {
  const rules = new Map<string, Rule>();
  for (const [, selectors, body] of sheet
    .replace(/\/\*[\s\S]*?\*\//g, "")
    .matchAll(/([^{}]+)\{([^{}]*)\}/g)) {
    const own: Rule = {};
    for (const [, property, token] of body.matchAll(
      /(?<![-\w])(color|background|background-color):\s*var\((--[\w-]+)\)\s*(?:!important\s*)?;/g,
    )) {
      own[property === "color" ? "color" : "background"] = token;
    }
    for (const selector of selectors.split(",").map((part) => part.trim())) {
      rules.set(selector, { ...rules.get(selector), ...own });
    }
  }
  return rules;
}

test.each(PRESETS)(
  "a rule with plain tokens for text and fill reads in the $label theme",
  (preset) => {
    const vars = { ...defaults, ...themeOf({ preset: preset.id }).vars };
    const unreadable = Object.entries(stylesheets).flatMap(([path, sheet]) => {
      const rules = rulesOf(sheet);
      return [...rules].flatMap(([selector, own]) => {
        if (selector.replace(/:not\([^)]*\)/g, "").includes(":disabled")) return [];
        // A state such as :hover keeps what it does not set itself.
        const base = selector.replace(/(:hover(:not\([^)]*\))*|\[aria-[^\]]+\])$/, "");
        const { color, background } = { ...rules.get(base), ...own };
        if (!color || !background || !vars[color] || !vars[background]) return [];
        const [fill, opacity] = parse(vars[background]);
        const under = mix(vars["--surface"], fill, opacity);
        const ratio = contrast(parse(vars[color])[0], under);
        return ratio < 4.5
          ? [`${path} ${selector}: ${color} on ${background} ${ratio.toFixed(2)}`]
          : [];
      });
    });

    expect(unreadable).toEqual([]);
  },
);

const scripts = import.meta.glob(["../**/*.{ts,tsx}", "!../**/*.test.*"], {
  query: "?raw",
  import: "default",
  eager: true,
}) as Record<string, string>;

// A reference to a property nobody sets drops the whole declaration, without a word.
test("every var() without a fallback names a property that is set somewhere", () => {
  const sources = Object.entries({ ...stylesheets, ...scripts });
  const set = new Set(
    sources.flatMap(([, text]) =>
      [...text.matchAll(/(--[\w-]+)["']?\s*(?::|\]:|,\s)/g)].map((match) => match[1]),
    ),
  );
  const unset = sources.flatMap(([path, text]) =>
    [...text.matchAll(/var\((--[\w-]+)\)/g)]
      .filter(([, name]) => !set.has(name) && !(name in defaults))
      .map(([, name]) => `${path}: ${name}`),
  );

  expect(unset).toEqual([]);
});
