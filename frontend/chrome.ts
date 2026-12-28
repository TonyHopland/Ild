const node = (
  globalThis as {
    process?: {
      env: Record<string, string | undefined>;
      getBuiltinModule(name: "node:fs"): { existsSync(path: string): boolean };
    };
  }
).process;
const env = node?.env ?? {};

const onPath = (env.PATH ?? "")
  .split(":")
  .map((folder) => `${folder}/google-chrome`)
  .find((path) => node?.getBuiltinModule("node:fs").existsSync(path));

// The browser tests run in the Chrome already on the machine; none is downloaded for them.
// CHROME_PATH points at another Chrome than `google-chrome` on PATH or at the usual place.
export const chromeLaunchOptions = {
  executablePath: env.CHROME_PATH ?? onPath ?? "/usr/bin/google-chrome",
  args: ["--no-sandbox"],
};
