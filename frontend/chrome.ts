import { existsSync } from "node:fs";

const env =
  (globalThis as { process?: { env?: Record<string, string | undefined> } }).process?.env ?? {};

const onPath = (env.PATH ?? "")
  .split(":")
  .map((folder) => `${folder}/google-chrome`)
  .find((path) => existsSync(path));

// The browser tests run in the Chrome already on the machine; none is downloaded for them.
// CHROME_PATH points at another Chrome than `google-chrome` on PATH or at the usual place.
export const chromeLaunchOptions = {
  executablePath: env.CHROME_PATH ?? onPath ?? "/usr/bin/google-chrome",
  args: ["--no-sandbox"],
};
