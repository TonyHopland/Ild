import { defineConfig } from "playwright/test";
import { chromeLaunchOptions } from "./chrome";
import limits from "./test-limits.json" with { type: "json" };

const env =
  (globalThis as { process?: { env?: Record<string, string | undefined> } }).process?.env ?? {};
const port = 4173;
const baseURL = `http://127.0.0.1:${port}`;

export default defineConfig({
  testDir: "e2e",
  outputDir: "e2e-artifacts",
  fullyParallel: true,
  workers: Math.min(4, Math.max(1, Math.floor(navigator.hardwareConcurrency / 2))),
  retries: 0,
  forbidOnly: !!env.CI,
  timeout: limits.testTimeoutMs,
  expect: { timeout: limits.waitTimeoutMs, toPass: { timeout: limits.waitTimeoutMs } },
  reporter: [["list"], ["junit", { outputFile: "e2e-results.xml" }]],
  use: {
    baseURL,
    launchOptions: chromeLaunchOptions,
    trace: "retain-on-failure",
    actionTimeout: limits.waitTimeoutMs,
    navigationTimeout: limits.waitTimeoutMs,
  },
  // Every test runs on the desktop; those tagged @phone run at phone width too.
  projects: [
    { name: "desktop", use: { viewport: { width: 1440, height: 900 } } },
    {
      name: "phone",
      grep: /@phone/,
      use: { viewport: { width: 390, height: 844 }, hasTouch: true },
    },
  ],
  // Serves the built app; the API and the hubs are mocked in the browser (e2e/support).
  webServer: {
    command: `vp preview --host 127.0.0.1 --port ${port} --strictPort`,
    url: baseURL,
    reuseExistingServer: false,
    timeout: limits.testTimeoutMs,
  },
});
