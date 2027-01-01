import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, spyOn, within } from "storybook/test";
import NetworkSettings from "./NetworkSettings";
import "../Settings.css";
import { aiProviderService, networkService, settingsService } from "../../../services/auth";
import type { NetworkLogEntry } from "../../../types";

const hoursAgo = (hours: number) => new Date(Date.now() - hours * 3_600_000).toISOString();

const row = (id: string, host: string, timestamp: string): NetworkLogEntry => ({
  id,
  host,
  port: 443,
  timestamp,
  decision: "Allowed",
  aiProviderId: "p1",
});

const meta = {
  title: "Settings/NetworkSettings",
  component: NetworkSettings,
  beforeEach: () => {
    spyOn(settingsService, "getRunHost").mockResolvedValue({ kind: "container" });
    spyOn(settingsService, "get").mockImplementation(async (key: string) => ({
      key,
      value: "monitor",
    }));
    spyOn(aiProviderService, "getAll").mockResolvedValue([]);
    spyOn(networkService, "getStatus").mockResolvedValue({
      enforcement: "enforced",
      reason: "Everything the agent sends goes through the proxy.",
      contained: true,
      proxyEnabled: true,
      proxyPort: 3128,
      directRoutes: [],
    });
    spyOn(networkService, "getEntries").mockResolvedValue([]);
    spyOn(networkService, "getForwards").mockResolvedValue([]);
    spyOn(networkService, "getProtected").mockResolvedValue([]);
  },
} satisfies Meta<typeof NetworkSettings>;

export default meta;
type Story = StoryObj<typeof meta>;

/** Every row shows its date, today's too, and a long host wraps beside it. */
export const RowsFromEarlierDays: Story = {
  beforeEach: () => {
    spyOn(networkService, "getLog").mockResolvedValue({
      entries: [
        row("a", "today.example", new Date().toISOString()),
        row("d", `${"very-long-subdomain.".repeat(5)}example.com`, new Date().toISOString()),
        row("b", "yesterday.example", hoursAgo(30)),
        row("c", "lastweek.example", hoursAgo(24 * 7)),
      ],
      hasMore: false,
    });
  },
  play: async ({ canvasElement }) => {
    const log = within(await within(canvasElement).findByLabelText("Traffic log"));
    const when = async (host: string) =>
      (await log.findByText(host)).closest("tr")!.querySelector("td")!.textContent!;
    const earlier = new Date(hoursAgo(24 * 7));
    await expect(await when("lastweek.example")).toContain(earlier.toLocaleDateString());
    await expect(await when("today.example")).toContain(new Date().toLocaleDateString());
  },
};

/** Under a blacklist an allow rule has no effect, so the row names the rule to remove. */
export const ForwardStoppedByABlockRule: Story = {
  beforeEach: () => {
    spyOn(settingsService, "get").mockImplementation(async (key: string) => ({
      key,
      value: "blacklist",
    }));
    spyOn(networkService, "getEntries").mockResolvedValue([
      {
        id: "b1",
        host: ".example.com",
        listKind: "Blacklist",
        aiProviderId: null,
        createdAt: hoursAgo(1),
      },
    ]);
    spyOn(networkService, "getForwards").mockResolvedValue([
      {
        id: "f1",
        name: "postgres",
        host: "db.example.com",
        port: 5432,
        localPort: 15432,
        createdAt: hoursAgo(1),
        decision: "Blocked",
        listenError: null,
      },
    ]);
    spyOn(networkService, "getLog").mockResolvedValue({ entries: [], hasMore: false });
  },
  play: async ({ canvasElement }) => {
    const forwards = within(await within(canvasElement).findByLabelText("Forwards"));
    await expect(await forwards.findByText(/remove under Rules: \.example\.com/)).toBeVisible();
    await expect(forwards.queryByRole("button", { name: /to whitelist/ })).toBeNull();
  },
};
