import { defineConfig } from "playwright/test";
import { chromeLaunchOptions } from "./chrome";

const env =
  (globalThis as { process?: { env?: Record<string, string | undefined> } }).process?.env ?? {};
const port = Number(env.E2E_PORT ?? 4173);
const baseURL = `http://127.0.0.1:${port}`;

export default defineConfig({
  testDir: "e2e",
  outputDir: "e2e-artifacts",
  fullyParallel: true,
  workers: 4,
  retries: 0,
  forbidOnly: !!env.CI,
  timeout: 15_000,
  reporter: [["list"], ["junit", { outputFile: "e2e-results.xml" }]],
  use: { baseURL, launchOptions: chromeLaunchOptions, trace: "retain-on-failure" },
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
  },
});
