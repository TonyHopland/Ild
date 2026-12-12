import type { StorybookConfig } from "@storybook/react-vite";

// Stories never open a hub connection: the real hook is swapped for a stub that reports a
// connected hub and listens to nothing, so a component that wants one renders without a server.
const fakeSignalR = new URL("./fakeSignalR.ts", import.meta.url).pathname;
const realSignalR = new URL("../src/hooks/useSignalR.ts", import.meta.url).pathname;

const config: StorybookConfig = {
  stories: ["../src/**/*.stories.tsx"],
  addons: ["@storybook/addon-vitest"],
  framework: "@storybook/react-vite",
  viteFinal: (viteConfig) => ({
    ...viteConfig,
    plugins: [
      ...(viteConfig.plugins ?? []),
      {
        name: "stories-fake-signalr",
        enforce: "pre",
        async resolveId(source, importer, options) {
          if (!importer || !/(^|\/)useSignalR$/.test(source)) return null;
          const resolved = await this.resolve(source, importer, { ...options, skipSelf: true });
          return resolved?.id === realSignalR ? fakeSignalR : null;
        },
      },
    ],
  }),
};

export default config;
