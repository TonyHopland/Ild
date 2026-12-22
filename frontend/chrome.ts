const env =
  (globalThis as { process?: { env?: Record<string, string | undefined> } }).process?.env ?? {};

// The browser tests run in the Chrome already on the machine; none is downloaded for them.
// CHROME_PATH points at another Chrome where it is not at the usual place.
export const chromeLaunchOptions = {
  executablePath: env.CHROME_PATH ?? "/usr/bin/google-chrome",
  args: ["--no-sandbox"],
};
