import { expect, test } from "vite-plus/test";

// Rules about the source itself that lint has no check for. Each failure says what to do instead.

const read = (files: Record<string, unknown>) => files as Record<string, string>;
const source = read(
  import.meta.glob(["./**/*.{ts,tsx}", "!./repositoryRules.test.ts"], {
    query: "?raw",
    import: "default",
    eager: true,
  }),
);
const e2e = read(
  import.meta.glob("../e2e/**/*.ts", { query: "?raw", import: "default", eager: true }),
);

// Pages from before the rule. Take one out when it gets a spec; add none.
const WITHOUT_SPEC = ["/chat/schedules"];

test("every page has an end-to-end test", () => {
  const specs = Object.entries(e2e)
    .filter(([path]) => path.endsWith(".spec.ts"))
    .map(([, text]) => text)
    .join("\n");
  const constants = source["./utils/constants.ts"];
  const pages = [...source["./App.tsx"].matchAll(/path="(\/[^":*]+?)\/?[":]/g)].map(
    (match) => match[1],
  );
  const visited = (page: string) => {
    const constant = new RegExp(`(\\w+): "${page}"`).exec(constants)?.[1];
    return (
      new RegExp(`["'\`]${page}["'\`?]`).test(specs) ||
      (constant !== undefined && new RegExp(`ROUTES\\.${constant}\\b`).test(specs))
    );
  };

  expect(pages.length).toBeGreaterThan(5);
  expect(
    [...new Set(pages)].filter((page) => page !== "/login" && !visited(page)),
    "Add a spec to frontend/e2e that opens the page and checks what the operator sees",
  ).toEqual(WITHOUT_SPEC);
});

test("end-to-end tests wait for the page, never for time", () => {
  expect(
    Object.keys(e2e).filter((path) => /waitForTimeout|setTimeout\(/.test(e2e[path])),
    "Wait for UI state with expect(locator).toBeVisible() and the like",
  ).toEqual([]);
});

// Suppressions from before the rule that do not say why. Lower a count when you fix one; raise none.
const UNEXPLAINED: Record<string, number> = {
  "./components/ErrorBoundary.tsx": 1,
  "./components/TerminalView.tsx": 1,
  "./components/workitem-v2/ActionThread.tsx": 1,
  "./components/workitem-v2/EditPanel.tsx": 2,
  "./components/workitem-v2/FilesPanel.tsx": 1,
  "./components/workitem-v2/WorkItemModalV2.tsx": 1,
  "./components/workitem-v2/useWorkItemDetail.ts": 1,
  "./pages/NeedsYou/index.tsx": 1,
  "./pages/Repositories/index.tsx": 1,
};

test("a lint suppression says why the rule is wrong there", () => {
  const unexplained = Object.fromEntries(
    Object.entries({ ...source, ...e2e })
      .map(([path, text]) => [
        path,
        text
          .split("\n")
          .filter((line) =>
            /(?:eslint|oxlint)-disable(?!.* -- \S)|@ts-(?:ignore|nocheck)|@ts-expect-error\s*$/.test(
              line,
            ),
          ).length,
      ])
      .filter(([, count]) => count),
  );

  expect(
    unexplained,
    "Fix the warning. Where the rule really is wrong, end the comment with ` -- why`",
  ).toEqual(UNEXPLAINED);
});

// Where colours are defined: the default theme, and what the other themes are made of.
const THEME_DEFINITIONS = ["./tokens.css", "./theme/themes.ts", "./theme/derive.ts"];

// Literals that are not the app's colours. Say why for each.
const COLOR_EXCEPTIONS: Record<string, string[]> = {
  // An issue number in a placeholder's description.
  "./components/PromptEditor.tsx": ["#123"],
  // What a colour input shows for "no colour chosen"; it takes nothing but a hex value.
  "./pages/LoopEditor/components/NodeSettingsModal.tsx": ["#000000"],
  // Names of the preview dot's tones, which its stylesheet draws from tokens.
  "./components/WorkItemCard.tsx": ["green", "red"],
  // The names of xterm's theme keys.
  "./theme/terminalTheme.ts": [
    "black",
    "red",
    "green",
    "yellow",
    "blue",
    "magenta",
    "cyan",
    "white",
  ],
  // A mask, where only the opacity counts.
  "./components/workitem-v2/workitem-v2.css": ["black"],
};

// The CSS named colours.
const NAMED = [
  "aliceblue antiquewhite aqua aquamarine azure beige bisque black blanchedalmond blue blueviolet brown",
  "burlywood cadetblue chartreuse chocolate coral cornflowerblue cornsilk crimson cyan darkblue darkcyan",
  "darkgoldenrod darkgr[ae]y darkgreen darkkhaki darkmagenta darkolivegreen darkorange darkorchid darkred",
  "darksalmon darkseagreen darkslateblue darkslategr[ae]y darkturquoise darkviolet deeppink deepskyblue",
  "dimgr[ae]y dodgerblue firebrick floralwhite forestgreen fuchsia gainsboro ghostwhite gold goldenrod",
  "gr[ae]y green greenyellow honeydew hotpink indianred indigo ivory khaki lavender lavenderblush",
  "lawngreen lemonchiffon lightblue lightcoral lightcyan lightgoldenrodyellow lightgr[ae]y lightgreen",
  "lightpink lightsalmon lightseagreen lightskyblue lightslategr[ae]y lightsteelblue lightyellow lime",
  "limegreen linen magenta maroon mediumaquamarine mediumblue mediumorchid mediumpurple mediumseagreen",
  "mediumslateblue mediumspringgreen mediumturquoise mediumvioletred midnightblue mintcream mistyrose",
  "moccasin navajowhite navy oldlace olive olivedrab orange orangered orchid palegoldenrod palegreen",
  "paleturquoise palevioletred papayawhip peachpuff peru pink plum powderblue purple rebeccapurple red",
  "rosybrown royalblue saddlebrown salmon sandybrown seagreen seashell sienna silver skyblue slateblue",
  "slategr[ae]y snow springgreen steelblue tan teal thistle tomato turquoise violet wheat white",
  "whitesmoke yellow yellowgreen",
]
  .join(" ")
  .split(" ")
  .join("|");
const NAME = `(?<![-\\w.#])(?:${NAMED})(?![-\\w(])`;
const COLOR_LITERALS = [
  /#(?:[0-9a-f]{8}|[0-9a-f]{6}|[0-9a-f]{3,4})\b/gi,
  /\b(?:rgba?|hsla?|hwb|oklab|oklch|lab|lch)\(\s*[\d.]+[^)]*\)/gi,
  // In the value of a colour declaration or of a gradient.
  new RegExp(
    `(?<=(?:(?:color|background|border[\\w-]*|outline|fill|stroke|shadow)\\s*[:=]\\s*["'{]*|gradient\\()[^;{}"'\\n]*)${NAME}`,
    "gi",
  ),
  // A string that is nothing but a colour, as in `ok ? "red" : "blue"`.
  new RegExp(`(?<=["'\`])(?:${NAMED})(?=["'\`])`, "g"),
];

test("colours are written only in the theme definitions", () => {
  const styles = read(
    import.meta.glob("./**/*.css", { query: "?raw", import: "default", eager: true }),
  );
  expect(styles["./tokens.css"], "stylesheets are read, not blanked").toContain("--bg:");
  const found = Object.fromEntries(
    Object.entries({ ...source, ...styles })
      .filter(
        ([path]) =>
          !THEME_DEFINITIONS.includes(path) && !/\.(test|stories)\.|test-|test-fixtures/.test(path),
      )
      .map(([path, text]) => {
        const code = text.replace(/\/\*[\s\S]*?\*\/|^\s*\/\/.*$/gm, "");
        const literals = COLOR_LITERALS.flatMap((pattern) => code.match(pattern) ?? []);
        return [path, literals.filter((l) => !COLOR_EXCEPTIONS[path]?.includes(l))] as const;
      })
      .filter(([, literals]) => literals.length),
  );

  expect(
    found,
    "Use a token from tokens.css (var(--…)); add one there, named for its role, if none fits",
  ).toEqual({});
});
