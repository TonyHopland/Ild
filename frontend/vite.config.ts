import { defineConfig } from "vite-plus";
import react from "@vitejs/plugin-react";
import { storybookTest } from "@storybook/addon-vitest/vitest-plugin";
import { playwright } from "@vitest/browser-playwright";
import { chromeLaunchOptions } from "./chrome";
import limits from "./test-limits.json" with { type: "json" };

const testLimits = {
  testTimeout: limits.testTimeoutMs,
  hookTimeout: limits.testTimeoutMs,
  expect: { poll: { timeout: limits.waitTimeoutMs } },
};

const env =
  (globalThis as { process?: { env?: Record<string, string | undefined> } }).process?.env ?? {};
const apiProxyTarget = env.ILD_API_PROXY_TARGET ?? "http://localhost:5000";

export default defineConfig({
  plugins: react(),
  server: {
    port: 3000,
    proxy: {
      "/api": {
        target: apiProxyTarget,
        changeOrigin: true,
        ws: true,
      },
      "/mcp": {
        target: apiProxyTarget,
        changeOrigin: true,
      },
      "/hubs": {
        target: apiProxyTarget,
        changeOrigin: true,
        ws: true,
      },
    },
  },
  build: {
    outDir: "dist",
    // Lowered for older browsers, React Flow's light-dark() follows the computer's light or dark
    // setting and ignores the theme's color-scheme.
    cssTarget: ["chrome123", "edge123", "firefox120", "safari17.5"],
    rolldownOptions: {
      // userPreferences.ts imports the auth service dynamically so a test setup file can seed the
      // store before a test's mocks are in place, not to split a chunk; skip that one warning only.
      onLog(level, log, handler) {
        if (log.code === "INEFFECTIVE_DYNAMIC_IMPORT" && log.id?.endsWith("/src/services/auth.ts"))
          return;
        handler(level, log);
      },
      output: {
        // Third-party code in its own chunks, so the app chunk stays small and a
        // release that only changes app code leaves the vendor chunks cached.
        // entriesAware keeps a library that only a lazy page imports in that
        // page's chunk rather than in the ones every page loads.
        codeSplitting: {
          groups: [
            {
              name: "react",
              test: /node_modules[\\/](react|react-dom|scheduler|react-router)[\\/]/,
              entriesAware: true,
            },
            {
              name: "markdown",
              test: /node_modules[\\/](react-markdown|remark-[^\\/]+|mdast-[^\\/]+|micromark[^\\/]*|unified|hast-[^\\/]+|highlight\.js|lowlight|vfile[^\\/]*|unist-[^\\/]+)[\\/]/,
              entriesAware: true,
            },
            { name: "xterm", test: /node_modules[\\/]@xterm[\\/]/, entriesAware: true },
            { name: "vendor", test: /node_modules[\\/]/, entriesAware: true },
          ],
        },
      },
    },
  },
  test: {
    ...testLimits,
    teardownTimeout: limits.testTimeoutMs,
    globals: true,
    setupFiles: ["./src/test-setup.ts"],
    exclude: ["**/node_modules/**", "dist/**"],
    pool: "vmThreads",
    // Per worker: a vm context is not freed until its worker is replaced.
    vmMemoryLimit: "256MB",
    // .ts tests run in node; one that needs a DOM opts in with a "// @vitest-environment jsdom" docblock.
    projects: [
      {
        extends: true,
        test: {
          name: "jsdom",
          environment: "jsdom",
          include: ["src/**/*.test.tsx"],
          setupFiles: ["./src/test-setup.ts", "./src/test-setup.dom.ts"],
        },
      },
      {
        extends: true,
        test: {
          name: "node",
          environment: "node",
          include: ["src/**/*.test.ts"],
          // Vitest blanks stylesheets unless told otherwise, and tests here read them (?raw).
          css: { include: /./ },
        },
      },
      // Every story is a test in headless Chrome; its play function is what it checks.
      {
        plugins: [storybookTest({ configDir: ".storybook" })],
        test: {
          ...testLimits,
          name: "storybook",
          browser: {
            connectTimeout: limits.testTimeoutMs,
            enabled: true,
            headless: true,
            provider: playwright({
              launchOptions: chromeLaunchOptions,
              actionTimeout: limits.waitTimeoutMs,
            }),
            instances: [{ browser: "chromium" }],
          },
        },
      },
    ],
  },
});
