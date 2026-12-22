import { afterEach, beforeEach, describe, expect, test, vi } from "vite-plus/test";
import { act, render, screen, cleanup, fireEvent, waitFor, within } from "@testing-library/react";
import NetworkSettings, { formatWhen, groupConsecutive } from "./NetworkSettings";
import * as signalRHook from "../../../hooks/useSignalR";
import * as services from "../../../services/auth";
import type {
  NetworkForward,
  NetworkLogEntry,
  NetworkPolicyEntry,
  NetworkProtectedDestination,
  NetworkStatus,
} from "../../../types";
import { WorkItemHubProvider } from "../../../hooks/useWorkItemHub";
import { Link, MemoryRouter } from "react-router";
import type { ReactNode } from "react";
import { fakeHub, routeHubs } from "../../../test-support";

function Providers({ children }: { children: ReactNode }) {
  return (
    <MemoryRouter>
      <WorkItemHubProvider>{children}</WorkItemHubProvider>
    </MemoryRouter>
  );
}

const hub = fakeHub();
const emit = hub.dispatch;

const enforced: NetworkStatus = {
  enforcement: "enforced",
  reason: "nftables rules drop everything uid 10002 sends except loopback and DNS.",
  contained: true,
  proxyEnabled: true,
  proxyPort: 3128,
  directRoutes: [],
};
const advisory: NetworkStatus = {
  enforcement: "advisory",
  reason: "NET_ADMIN is not granted to the container.",
  contained: false,
  proxyEnabled: true,
  proxyPort: 3128,
  directRoutes: [],
};

const github: NetworkPolicyEntry = {
  id: "e1",
  host: ".github.com",
  listKind: "Whitelist",
  aiProviderId: null,
  createdAt: "2026-09-01T10:00:00Z",
};
const evil: NetworkPolicyEntry = {
  id: "e2",
  host: "evil.example",
  listKind: "Blacklist",
  aiProviderId: "p1",
  createdAt: "2026-09-01T10:00:00Z",
};
const npmLine: NetworkLogEntry = {
  id: "l1",
  host: "registry.npmjs.org",
  port: 443,
  timestamp: "2026-09-02T12:00:00Z",
  decision: "Blocked",
  aiProviderId: "p1",
};

const database: NetworkProtectedDestination = {
  id: "database",
  name: "ILD database",
  hosts: ["db.example"],
  addresses: ["10.0.0.7"],
  ranges: [],
  enabled: true,
};

const postgres: NetworkForward = {
  id: "f1",
  name: "postgres",
  host: "postgres",
  port: 5432,
  localPort: 15432,
  createdAt: "2026-09-01T10:00:00Z",
  decision: "Advisory",
  listenError: null,
};

function mockServices(
  status: NetworkStatus = enforced,
  mode = "monitor",
  forwards: NetworkForward[] = [postgres],
  runHost: "local" | "container" | "kubernetes" = "container",
) {
  vi.spyOn(services.settingsService, "getRunHost").mockResolvedValue({ kind: runHost });
  routeHubs(signalRHook, { "/hubs/work-item": hub });
  vi.spyOn(services.networkService, "getStatus").mockResolvedValue(status);
  vi.spyOn(services.networkService, "getEntries").mockResolvedValue([github, evil]);
  vi.spyOn(services.networkService, "getForwards").mockResolvedValue(forwards);
  vi.spyOn(services.networkService, "getProtected").mockResolvedValue([database]);
  vi.spyOn(services.networkService, "getLog").mockResolvedValue({
    entries: [npmLine],
    hasMore: false,
  });
  vi.spyOn(services.settingsService, "get").mockImplementation(async (key: string) => ({
    key,
    value: key === services.NetworkSettingKeys.Mode ? mode : "30",
  }));
  vi.spyOn(services.aiProviderService, "getAll").mockResolvedValue([
    { id: "p1", name: "Claude", type: "claude-code" } as any,
  ]);
}

const trafficLog = () => within(screen.getByLabelText("Traffic log"));
const forwardTable = async () => within(await screen.findByLabelText("Forwards"));
const forwardRow = async (name: string) =>
  within(
    (await screen.findByRole("button", { name: `Remove the ${name} forward` })).closest("tr")!,
  );
const modeButton = (name: string) =>
  within(screen.getByRole("group", { name: "Filter mode" })).getByRole("button", { name });

beforeEach(() => hub.reset());
afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

describe("Network settings", () => {
  test("shows both lists in one rule table with their scope", async () => {
    mockServices();
    render(<NetworkSettings />, { wrapper: Providers });

    const rules = within(await screen.findByLabelText("Network rules"));
    const allow = rules.getByText(".github.com").closest("tr")!;
    expect(within(allow).getByText("Allow")).toBeTruthy();
    expect(within(allow).getByText("All providers")).toBeTruthy();
    expect(within(allow).getByText(/every subdomain/i)).toBeTruthy();

    const block = rules.getByText("evil.example").closest("tr")!;
    expect(within(block).getByText("Block")).toBeTruthy();
    expect(within(block).getByText("Claude")).toBeTruthy();
    expect(within(block).getByText(/exactly/i)).toBeTruthy();
  });

  test("marks the rules the current mode ignores", async () => {
    mockServices(enforced, "whitelist");
    render(<NetworkSettings />, { wrapper: Providers });

    const rules = within(await screen.findByLabelText("Network rules"));
    await waitFor(() => expect(modeButton("Whitelist").getAttribute("aria-pressed")).toBe("true"));

    const block = rules.getByText("evil.example").closest("tr")!;
    expect(within(block).getByText("not in effect")).toBeTruthy();
    const allow = rules.getByText(".github.com").closest("tr")!;
    expect(within(allow).queryByText("not in effect")).toBeNull();
  });

  test("shows a banner when enforcement is advisory", async () => {
    mockServices(advisory);
    render(<NetworkSettings />, { wrapper: Providers });

    const banner = await screen.findByRole("status");
    expect(banner.textContent).toMatch(/advisory mode/i);
    expect(banner.textContent).toContain("NET_ADMIN is not granted");
  });

  test("says the limits are unverified rather than enforced before a probe has run", async () => {
    mockServices({ ...enforced, enforcement: "unverified", reason: "No run has checked yet." });
    render(<NetworkSettings />, { wrapper: Providers });

    const banner = await screen.findByRole("status");
    expect(banner.textContent).toMatch(/not verified/i);
  });

  test("lists the protected destinations and switches one off only after a confirmation", async () => {
    mockServices();
    const setProtected = vi
      .spyOn(services.networkService, "setProtected")
      .mockResolvedValue({ ...database, enabled: false });
    render(<NetworkSettings />, { wrapper: Providers });

    const row = (await screen.findByText("ILD database")).closest("tr")!;
    expect(within(row).getByText("10.0.0.7")).toBeTruthy();

    fireEvent.click(within(row).getByLabelText("Protect ILD database"));
    expect(setProtected).not.toHaveBeenCalled();
    fireEvent.click(await screen.findByRole("button", { name: "Switch off" }));

    await waitFor(() => expect(setProtected).toHaveBeenCalledWith("database", false));
    expect((await screen.findByRole("alert")).textContent).toMatch(/ILD.s database/);
  });

  test("a protected destination with only ranges lists them, and one with nothing shows a dash", async () => {
    mockServices();
    vi.spyOn(services.networkService, "getProtected").mockResolvedValue([
      {
        id: "link-local",
        name: "Link-local and cloud metadata addresses",
        hosts: [],
        addresses: [],
        ranges: ["169.254.0.0/16", "fe80::/10", "fd00:ec2::254"],
        enabled: true,
      },
      { id: "empty", name: "Nothing yet", hosts: [], addresses: [], ranges: [], enabled: true },
    ]);
    render(<NetworkSettings />, { wrapper: Providers });

    const row = (await screen.findByText("Link-local and cloud metadata addresses")).closest("tr")!;
    expect(within(row).getByText("169.254.0.0/16, fe80::/10, fd00:ec2::254")).toBeTruthy();
    const empty = screen.getByText("Nothing yet").closest("tr")!;
    expect(within(empty).getByText("—")).toBeTruthy();
  });

  test("a protected refusal in the log links to the protections instead of offering a rule", async () => {
    mockServices();
    vi.spyOn(services.networkService, "getLog").mockResolvedValue({
      entries: [{ ...npmLine, host: "db.example", port: 5432, reason: "protected: ILD database" }],
      hasMore: false,
    });
    render(<NetworkSettings />, { wrapper: Providers });

    const log = within(await screen.findByLabelText("Traffic log"));
    const row = (await log.findByText("db.example")).closest("tr")!;
    expect(within(row).getByText("protected: ILD database")).toBeTruthy();
    expect(within(row).getByRole("link", { name: "Protected destinations" })).toBeTruthy();
    expect(within(row).queryByText("Allow")).toBeNull();
  });

  test("a private-address refusal in the log links to the protections", async () => {
    mockServices();
    vi.spyOn(services.networkService, "getLog").mockResolvedValue({
      entries: [
        {
          ...npmLine,
          host: "10.1.2.3",
          port: 5432,
          reason: "protected: Private and cluster-internal addresses",
        },
      ],
      hasMore: false,
    });
    render(<NetworkSettings />, { wrapper: Providers });

    const row = (
      await within(await screen.findByLabelText("Traffic log")).findByText("10.1.2.3")
    ).closest("tr")!;
    expect(within(row).getByRole("link", { name: "Protected destinations" })).toBeTruthy();
    expect(within(row).queryByText("Allow")).toBeNull();
  });

  test("saves the mode and reverts when the save fails", async () => {
    mockServices(enforced, "monitor");
    const put = vi
      .spyOn(services.settingsService, "put")
      .mockResolvedValueOnce({ key: services.NetworkSettingKeys.Mode, value: "whitelist" })
      .mockRejectedValueOnce({
        status: 400,
        message: "network.mode must be off, monitor, whitelist or blacklist",
      });
    render(<NetworkSettings />, { wrapper: Providers });

    await waitFor(() => expect(modeButton("Monitor").getAttribute("aria-pressed")).toBe("true"));

    fireEvent.click(modeButton("Whitelist"));
    await waitFor(() =>
      expect(put).toHaveBeenCalledWith(services.NetworkSettingKeys.Mode, "whitelist"),
    );
    expect(modeButton("Whitelist").getAttribute("aria-pressed")).toBe("true");

    fireEvent.click(modeButton("Blacklist"));
    await screen.findByText(/must be off, monitor, whitelist or blacklist/i);
    expect(modeButton("Whitelist").getAttribute("aria-pressed")).toBe("true");
  });

  test("adds a rule of either kind, scoped to a provider", async () => {
    mockServices();
    const created: NetworkPolicyEntry = {
      id: "e3",
      host: "api.anthropic.com",
      listKind: "Blacklist",
      aiProviderId: "p1",
      createdAt: "2026-09-02T12:00:00Z",
    };
    const add = vi.spyOn(services.networkService, "addEntry").mockResolvedValue(created);
    render(<NetworkSettings />, { wrapper: Providers });

    const input = await screen.findByLabelText("Host pattern");
    fireEvent.change(input, { target: { value: "api.anthropic.com" } });
    fireEvent.click(within(screen.getByRole("group", { name: "Rule kind" })).getByText("Block"));
    fireEvent.change(screen.getByLabelText("Scope for the new rule"), { target: { value: "p1" } });
    fireEvent.click(screen.getByRole("button", { name: "Add rule" }));

    await waitFor(() =>
      expect(add).toHaveBeenCalledWith({
        host: "api.anthropic.com",
        listKind: "Blacklist",
        aiProviderId: "p1",
      }),
    );
    const rules = within(screen.getByLabelText("Network rules"));
    expect(await rules.findByText("api.anthropic.com")).toBeTruthy();
  });

  test("adds a rule to the installers' scope and shows it as such", async () => {
    mockServices();
    const created: NetworkPolicyEntry = {
      id: "e5",
      host: "binaries.example",
      listKind: "Whitelist",
      aiProviderId: null,
      installers: true,
      createdAt: "2026-09-02T12:00:00Z",
    };
    const add = vi.spyOn(services.networkService, "addEntry").mockResolvedValue(created);
    render(<NetworkSettings />, { wrapper: Providers });

    fireEvent.change(await screen.findByLabelText("Host pattern"), {
      target: { value: "binaries.example" },
    });
    fireEvent.change(screen.getByLabelText("Scope for the new rule"), {
      target: { value: "installers" },
    });
    fireEvent.click(screen.getByRole("button", { name: "Add rule" }));

    await waitFor(() =>
      expect(add).toHaveBeenCalledWith({
        host: "binaries.example",
        listKind: "Whitelist",
        aiProviderId: null,
        installers: true,
      }),
    );
    const row = (
      await within(screen.getByLabelText("Network rules")).findByText("binaries.example")
    ).closest("tr")!;
    expect(within(row).getByText("Installers")).toBeTruthy();
  });

  test("names the zone of an installer's connection and promotes it to the installers' scope", async () => {
    mockServices();
    vi.spyOn(services.networkService, "getLog").mockResolvedValue({
      entries: [
        {
          id: "l2",
          host: "binaries.example",
          port: 443,
          timestamp: "2026-09-02T12:00:00Z",
          decision: "Blocked",
          aiProviderId: null,
          installer: "repo-0123",
        },
      ],
      hasMore: false,
    });
    const promoted: NetworkPolicyEntry = {
      id: "e6",
      host: "binaries.example",
      listKind: "Whitelist",
      aiProviderId: null,
      installers: true,
      createdAt: "2026-09-02T12:00:00Z",
    };
    const promote = vi
      .spyOn(services.networkService, "addLogEntryToList")
      .mockResolvedValue(promoted);
    render(<NetworkSettings />, { wrapper: Providers });

    expect(await screen.findByText("Installer: repo-0123")).toBeTruthy();
    fireEvent.click(
      await screen.findByRole("button", { name: "Add binaries.example to whitelist" }),
    );

    await waitFor(() => expect(promote).toHaveBeenCalledWith("l2", "Whitelist", false, true));
  });

  test("marks a model call made through the gateway and keeps it apart from a proxied connection to the same host", async () => {
    mockServices();
    const row = {
      port: 443,
      timestamp: "2026-09-02T12:00:00Z",
      decision: "Allowed",
      aiProviderId: null,
    } as const;
    vi.spyOn(services.networkService, "getLog").mockResolvedValue({
      entries: [
        { ...row, id: "g1", host: "api.example", via: "gateway" },
        { ...row, id: "g2", host: "api.example" },
      ],
      hasMore: false,
    });
    render(<NetworkSettings />, { wrapper: Providers });

    expect(await screen.findAllByText(/via model gateway/)).toHaveLength(1);
    expect(screen.getAllByText("api.example")).toHaveLength(2);
  });

  test("spells out what the pattern being typed will match", async () => {
    mockServices();
    render(<NetworkSettings />, { wrapper: Providers });

    fireEvent.change(await screen.findByLabelText("Host pattern"), {
      target: { value: ".example.com" },
    });
    expect(screen.getByText(/matches example\.com and every subdomain of it/i)).toBeTruthy();
  });

  test("shows the server's reason when a host is refused", async () => {
    mockServices();
    vi.spyOn(services.networkService, "addEntry").mockRejectedValue({
      status: 400,
      message: "Enter a host name, not a URL",
    });
    render(<NetworkSettings />, { wrapper: Providers });

    fireEvent.change(await screen.findByLabelText("Host pattern"), {
      target: { value: "https://evil.example" },
    });
    fireEvent.click(screen.getByRole("button", { name: "Add rule" }));

    expect(await screen.findByText("Enter a host name, not a URL")).toBeTruthy();
  });

  test("filters the rules", async () => {
    mockServices();
    render(<NetworkSettings />, { wrapper: Providers });

    await screen.findByText("evil.example");
    fireEvent.change(screen.getByLabelText("Filter rules"), { target: { value: "github" } });

    const rules = within(screen.getByLabelText("Network rules"));
    expect(rules.getByText(".github.com")).toBeTruthy();
    expect(rules.queryByText("evil.example")).toBeNull();
  });

  test("filters the rules down to one kind", async () => {
    mockServices();
    render(<NetworkSettings />, { wrapper: Providers });
    await screen.findByText("evil.example");

    const kinds = within(screen.getByRole("group", { name: "Rule kind filter" }));
    fireEvent.click(kinds.getByRole("button", { name: "Allow" }));

    let rules = within(screen.getByLabelText("Network rules"));
    expect(rules.getByText(".github.com")).toBeTruthy();
    expect(rules.queryByText("evil.example")).toBeNull();

    fireEvent.click(kinds.getByRole("button", { name: "Block" }));

    rules = within(screen.getByLabelText("Network rules"));
    expect(rules.getByText("evil.example")).toBeTruthy();
    expect(rules.queryByText(".github.com")).toBeNull();

    fireEvent.click(kinds.getByRole("button", { name: "All" }));

    rules = within(screen.getByLabelText("Network rules"));
    expect(rules.getByText(".github.com")).toBeTruthy();
    expect(rules.getByText("evil.example")).toBeTruthy();
  });

  test("says a filter matched nothing rather than that there are no rules", async () => {
    mockServices();
    render(<NetworkSettings />, { wrapper: Providers });
    await screen.findByText("evil.example");

    fireEvent.change(screen.getByLabelText("Filter rules"), { target: { value: "nothing" } });

    expect(screen.getByText(/no rule matches that filter/i)).toBeTruthy();
    expect(screen.queryByText(/no rules yet/i)).toBeNull();
  });

  test("removes an entry", async () => {
    mockServices();
    const remove = vi.spyOn(services.networkService, "deleteEntry").mockResolvedValue(undefined);
    render(<NetworkSettings />, { wrapper: Providers });

    fireEvent.click(
      await screen.findByRole("button", { name: "Remove .github.com from the whitelist" }),
    );

    await waitFor(() => expect(remove).toHaveBeenCalledWith("e1"));
    await waitFor(() => expect(screen.queryByText(".github.com")).toBeNull());
  });

  test("promotes a log line and then reports the rule that covers it", async () => {
    mockServices();
    const promoted: NetworkPolicyEntry = {
      id: "e4",
      host: "registry.npmjs.org",
      listKind: "Whitelist",
      aiProviderId: null,
      createdAt: "2026-09-02T12:00:00Z",
    };
    const promote = vi
      .spyOn(services.networkService, "addLogEntryToList")
      .mockResolvedValue(promoted);
    render(<NetworkSettings />, { wrapper: Providers });

    fireEvent.click(
      await screen.findByRole("button", { name: "Add registry.npmjs.org to whitelist" }),
    );
    await waitFor(() => expect(promote).toHaveBeenCalledWith("l1", "Whitelist"));

    const rules = within(screen.getByLabelText("Network rules"));
    expect(await rules.findByText("registry.npmjs.org")).toBeTruthy();
    expect(trafficLog().getByText(/covered by/i)).toBeTruthy();
    expect(
      screen.queryByRole("button", { name: "Add registry.npmjs.org to whitelist" }),
    ).toBeNull();
  });

  test("loads a host from the log into the rule form instead of committing it", async () => {
    mockServices();
    const add = vi.spyOn(services.networkService, "addEntry");
    render(<NetworkSettings />, { wrapper: Providers });

    fireEvent.click(
      await screen.findByRole("button", { name: "Write a rule for registry.npmjs.org" }),
    );

    const host = screen.getByLabelText("Host pattern") as HTMLInputElement;
    expect(host.value).toBe("registry.npmjs.org");
    expect(add).not.toHaveBeenCalled();
  });

  test("Enter in an empty host field adds nothing", async () => {
    mockServices();
    const add = vi.spyOn(services.networkService, "addEntry");
    render(<NetworkSettings />, { wrapper: Providers });

    const host = await screen.findByLabelText("Host pattern");
    fireEvent.change(host, { target: { value: "   " } });
    fireEvent.keyDown(host, { key: "Enter" });

    expect(add).not.toHaveBeenCalled();
  });

  test("the host loaded from the log can be widened before it is added", async () => {
    mockServices();
    const add = vi.spyOn(services.networkService, "addEntry").mockResolvedValue({
      id: "e9",
      host: ".npmjs.org",
      listKind: "Whitelist",
      aiProviderId: null,
      createdAt: "2026-09-02T12:00:00Z",
    });
    render(<NetworkSettings />, { wrapper: Providers });

    fireEvent.click(
      await screen.findByRole("button", { name: "Write a rule for registry.npmjs.org" }),
    );
    fireEvent.change(screen.getByLabelText("Host pattern"), { target: { value: ".npmjs.org" } });
    fireEvent.click(screen.getByRole("button", { name: "Add rule" }));

    await waitFor(() =>
      expect(add).toHaveBeenCalledWith({
        host: ".npmjs.org",
        listKind: "Whitelist",
        aiProviderId: null,
      }),
    );
  });

  test("shows a forward's destination, its loopback address and that it is listening", async () => {
    mockServices();
    render(<NetworkSettings />, { wrapper: Providers });

    const row = await forwardRow("postgres");
    expect(await row.findByText(/Preferred: a TLS client/)).toBeTruthy();
    // The destination column and the preferred real-name form both show host:port.
    expect(row.getAllByText(":5432")).toHaveLength(2);
    expect(row.getByText("127.0.0.1")).toBeTruthy();
    expect(row.getByText(":15432")).toBeTruthy();
    expect(row.getByText(/Preferred: a TLS client/)).toBeTruthy();
    expect(row.getByText("Listening")).toBeTruthy();
  });

  test("a forward to an IP address says it has the loopback form only", async () => {
    mockServices(enforced, "monitor", [{ ...postgres, host: "10.0.0.5" }]);
    render(<NetworkSettings />, { wrapper: Providers });

    const row = await forwardRow("postgres");
    expect(await row.findByText(/loopback only/)).toBeTruthy();
    expect(row.queryByText(/Preferred:/)).toBeNull();
  });

  test.each(["local", "kubernetes"] as const)(
    "a forward under the %s run host shows the loopback form only",
    async (kind) => {
      mockServices(enforced, "monitor", [postgres], kind);
      render(<NetworkSettings />, { wrapper: Providers });

      const row = await forwardRow("postgres");
      await waitFor(() => expect(services.settingsService.getRunHost).toHaveBeenCalled());
      expect(row.queryByText(/Preferred:/)).toBeNull();
      expect(row.getAllByText(":5432")).toHaveLength(1);
      expect(row.getByText("Point a client at 127.0.0.1:15432.")).toBeTruthy();
    },
  );

  test("a forward shows no real-name form while the run host is unknown", async () => {
    mockServices();
    vi.spyOn(services.settingsService, "getRunHost").mockRejectedValue(new Error("down"));
    render(<NetworkSettings />, { wrapper: Providers });

    const row = await forwardRow("postgres");
    await waitFor(() => expect(services.settingsService.getRunHost).toHaveBeenCalled());
    expect(row.getByText("Point a client at 127.0.0.1:15432.")).toBeTruthy();
    expect(row.queryByText(/Preferred:/)).toBeNull();
  });

  test("a forward whose local port will not bind says so on its own row", async () => {
    mockServices(enforced, "monitor", [
      { ...postgres, listenError: "Local port 15432 is already in use by something else" },
    ]);
    render(<NetworkSettings />, { wrapper: Providers });

    const row = await forwardRow("postgres");
    expect(row.getByText("Local port unavailable")).toBeTruthy();
    expect(row.getByText(/already in use by something else/i)).toBeTruthy();
  });

  test("a forward the mode blocks is whitelisted in the same click", async () => {
    mockServices(enforced, "whitelist", [{ ...postgres, decision: "Blocked" }]);
    const add = vi.spyOn(services.networkService, "addEntry").mockResolvedValue({
      id: "e7",
      host: "postgres",
      listKind: "Whitelist",
      aiProviderId: null,
      createdAt: "2026-09-02T12:00:00Z",
    });
    const getForwards = vi
      .spyOn(services.networkService, "getForwards")
      .mockResolvedValueOnce([{ ...postgres, decision: "Blocked" }])
      .mockResolvedValue([postgres]);
    render(<NetworkSettings />, { wrapper: Providers });

    const row = await forwardRow("postgres");
    expect(row.getByText("Host not allowed by current mode")).toBeTruthy();
    fireEvent.click(row.getByRole("button", { name: "Add postgres to whitelist" }));

    await waitFor(() =>
      expect(add).toHaveBeenCalledWith({
        host: "postgres",
        listKind: "Whitelist",
        aiProviderId: null,
      }),
    );
    await waitFor(() => expect(getForwards).toHaveBeenCalledTimes(2));
    expect(await (await forwardTable()).findByText("Listening")).toBeTruthy();
  });

  test("adds a forward and reports the server's reason when one is refused", async () => {
    mockServices();
    const add = vi
      .spyOn(services.networkService, "addForward")
      .mockRejectedValueOnce({
        status: 400,
        message: "A forward needs one destination, not a pattern: drop the leading dot or *",
      })
      .mockResolvedValue({ ...postgres, id: "f2", name: "redis", host: "cache", port: 6379 });
    render(<NetworkSettings />, { wrapper: Providers });
    await forwardRow("postgres");

    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "redis" } });
    fireEvent.change(screen.getByLabelText("Destination host"), {
      target: { value: ".example.com" },
    });
    fireEvent.change(screen.getByLabelText("Destination port"), { target: { value: "6379" } });
    fireEvent.change(screen.getByLabelText("Local port"), { target: { value: "16379" } });
    fireEvent.click(screen.getByRole("button", { name: "Add forward" }));

    expect(await screen.findByText(/not a pattern/i)).toBeTruthy();

    fireEvent.change(screen.getByLabelText("Destination host"), { target: { value: "cache" } });
    fireEvent.click(screen.getByRole("button", { name: "Add forward" }));

    await waitFor(() =>
      expect(add).toHaveBeenLastCalledWith({
        name: "redis",
        host: "cache",
        port: 6379,
        localPort: 16379,
      }),
    );
    expect(await (await forwardTable()).findByText("redis")).toBeTruthy();
  });

  test("will not send a forward whose ports are blank or not numbers", async () => {
    mockServices();
    const add = vi.spyOn(services.networkService, "addForward");
    render(<NetworkSettings />, { wrapper: Providers });
    await forwardRow("postgres");

    const addButton = () =>
      screen.getByRole("button", { name: "Add forward" }) as HTMLButtonElement;
    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "redis" } });
    fireEvent.change(screen.getByLabelText("Destination host"), { target: { value: "cache" } });
    expect(addButton().disabled).toBe(true);

    fireEvent.change(screen.getByLabelText("Destination port"), { target: { value: "63a79" } });
    fireEvent.change(screen.getByLabelText("Local port"), { target: { value: "16379" } });
    expect(addButton().disabled).toBe(true);
    expect(screen.getByText(/whole numbers between 1 and 65535/i)).toBeTruthy();

    fireEvent.change(screen.getByLabelText("Destination port"), { target: { value: "6379" } });
    expect(addButton().disabled).toBe(false);
    expect(add).not.toHaveBeenCalled();
  });

  // `Number` reads both as ports in range, so they would have been sent as 1000
  // and 16 — values nobody typed.
  test.each(["1e3", "0x10", "+80", "80.0"])(
    "refuses %s as a port rather than coercing it",
    async (typed) => {
      mockServices();
      render(<NetworkSettings />, { wrapper: Providers });
      await forwardRow("postgres");

      fireEvent.change(screen.getByLabelText("Name"), { target: { value: "redis" } });
      fireEvent.change(screen.getByLabelText("Destination host"), { target: { value: "cache" } });
      fireEvent.change(screen.getByLabelText("Destination port"), { target: { value: typed } });
      fireEvent.change(screen.getByLabelText("Local port"), { target: { value: "16379" } });

      expect(
        (screen.getByRole("button", { name: "Add forward" }) as HTMLButtonElement).disabled,
      ).toBe(true);
      expect(screen.getByText(/whole numbers between 1 and 65535/i)).toBeTruthy();
    },
  );

  test("Enter neither submits an incomplete forward nor sends a second while one is in flight", async () => {
    mockServices();
    let inFlight: (() => void) | null = null;
    const add = vi
      .spyOn(services.networkService, "addForward")
      .mockImplementation(
        () => new Promise((resolve) => (inFlight = () => resolve({ ...postgres, id: "f2" }))),
      );
    render(<NetworkSettings />, { wrapper: Providers });
    await forwardRow("postgres");

    // Enter reaches add() past the disabled button, so the form must guard itself.
    const name = screen.getByLabelText("Name");
    fireEvent.keyDown(name, { key: "Enter" });
    expect(add).not.toHaveBeenCalled();

    fireEvent.change(name, { target: { value: "redis" } });
    fireEvent.change(screen.getByLabelText("Destination host"), { target: { value: "cache" } });
    fireEvent.keyDown(name, { key: "Enter" });
    expect(add).not.toHaveBeenCalled();

    fireEvent.change(screen.getByLabelText("Destination port"), { target: { value: "6379" } });
    fireEvent.change(screen.getByLabelText("Local port"), { target: { value: "16379" } });

    fireEvent.keyDown(name, { key: "Enter" });
    await waitFor(() => expect(add).toHaveBeenCalledTimes(1));

    fireEvent.keyDown(name, { key: "Enter" });
    fireEvent.click(screen.getByRole("button", { name: "Add forward" }));
    expect(add).toHaveBeenCalledTimes(1);

    inFlight!();
    await waitFor(() => expect(add).toHaveBeenCalledTimes(1));
  });

  test("removes a forward", async () => {
    mockServices();
    const remove = vi.spyOn(services.networkService, "deleteForward").mockResolvedValue(undefined);
    render(<NetworkSettings />, { wrapper: Providers });

    fireEvent.click(await screen.findByRole("button", { name: "Remove the postgres forward" }));

    await waitFor(() => expect(remove).toHaveBeenCalledWith("f1"));
    expect(await screen.findByText(/no forwards yet/i)).toBeTruthy();
  });

  test("re-reads the forwards when the policy changes", async () => {
    mockServices();
    render(<NetworkSettings />, { wrapper: Providers });
    await forwardRow("postgres");

    vi.spyOn(services.networkService, "getForwards").mockResolvedValue([
      { ...postgres, id: "f3", name: "smtp", host: "mail.internal", port: 25, localPort: 10025 },
    ]);
    emit("NetworkPolicyChanged", {});

    expect(await (await forwardTable()).findByText("smtp")).toBeTruthy();
    await waitFor(() =>
      expect(screen.queryByRole("button", { name: "Remove the postgres forward" })).toBeNull(),
    );
  });

  test("clears the log", async () => {
    mockServices();
    const clear = vi.spyOn(services.networkService, "clearLog").mockResolvedValue({ removed: 1 });
    render(<NetworkSettings />, { wrapper: Providers });

    fireEvent.click(await screen.findByRole("button", { name: /clear log/i }));

    await waitFor(() => expect(clear).toHaveBeenCalled());
    expect(await screen.findByText(/no destinations recorded yet/i)).toBeTruthy();
    expect((screen.getByRole("button", { name: /clear log/i }) as HTMLButtonElement).disabled).toBe(
      true,
    );
  });

  test("saves a log retention window", async () => {
    mockServices();
    const put = vi
      .spyOn(services.settingsService, "put")
      .mockResolvedValue({ key: services.NetworkSettingKeys.LogRetentionDays, value: "7" });
    render(<NetworkSettings />, { wrapper: Providers });

    const input = (await screen.findByLabelText("Delete log entries after")) as HTMLInputElement;
    await waitFor(() => expect(input.value).toBe("30"));

    fireEvent.change(input, { target: { value: "7" } });
    fireEvent.blur(input);

    await waitFor(() =>
      expect(put).toHaveBeenCalledWith(services.NetworkSettingKeys.LogRetentionDays, "7"),
    );
  });

  test("refuses a log retention window outside the allowed range without calling the server", async () => {
    mockServices();
    const put = vi.spyOn(services.settingsService, "put");
    render(<NetworkSettings />, { wrapper: Providers });

    const input = (await screen.findByLabelText("Delete log entries after")) as HTMLInputElement;
    await waitFor(() => expect(input.value).toBe("30"));

    fireEvent.change(input, { target: { value: "3651" } });
    fireEvent.blur(input);

    expect(await screen.findByText(/between 0 \(disabled\) and 3650/i)).toBeTruthy();
    expect(put).not.toHaveBeenCalled();
  });

  test("a retention sweep re-reads the log rather than emptying the view", async () => {
    mockServices();
    render(<NetworkSettings />, { wrapper: Providers });
    await screen.findByText("registry.npmjs.org");

    const survivor: NetworkLogEntry = {
      id: "l9",
      host: "api.anthropic.com",
      port: 443,
      timestamp: "2026-09-04T12:00:00Z",
      decision: "Allowed",
      aiProviderId: null,
    };
    vi.spyOn(services.networkService, "getLog").mockResolvedValue({
      entries: [survivor],
      hasMore: false,
    });
    emit("NetworkLogCleared", {});

    expect(await trafficLog().findByText("api.anthropic.com")).toBeTruthy();
    await waitFor(() => expect(trafficLog().queryByText("registry.npmjs.org")).toBeNull());
  });

  test("a decision that arrives as a number still renders as its name", async () => {
    mockServices();
    render(<NetworkSettings />, { wrapper: Providers });
    await screen.findByText("registry.npmjs.org");

    emit("NetworkLogAppended", {
      id: "l3",
      host: "numeric.example",
      port: 443,
      timestamp: "2026-09-02T12:02:00Z",
      decision: 1,
      aiProviderId: null,
    });

    const row = (await screen.findByText("numeric.example")).closest("tr")!;
    expect(within(row).getByText("Blocked")).toBeTruthy();
  });

  test("collapses a run of identical destinations into one counted row", async () => {
    mockServices();
    render(<NetworkSettings />, { wrapper: Providers });
    await screen.findByText("registry.npmjs.org");

    for (const id of ["l2", "l3"]) {
      emit("NetworkLogAppended", {
        ...npmLine,
        id,
        timestamp: `2026-09-02T12:0${id === "l2" ? 1 : 2}:00Z`,
      } satisfies NetworkLogEntry);
    }

    await waitFor(() => expect(trafficLog().getByText("×3")).toBeTruthy());
    expect(trafficLog().getAllByText("registry.npmjs.org")).toHaveLength(1);

    fireEvent.click(screen.getByLabelText("Group repeats"));
    await waitFor(() => expect(trafficLog().getAllByText("registry.npmjs.org")).toHaveLength(3));
  });

  test("groups only runs that are actually consecutive", () => {
    const line = (id: string, host: string): NetworkLogEntry => ({
      ...npmLine,
      id,
      host,
    });
    const groups = groupConsecutive([
      line("1", "a.example"),
      line("2", "a.example"),
      line("3", "b.example"),
      line("4", "a.example"),
    ]);

    expect(groups.map((g) => [g.entry.host, g.count])).toEqual([
      ["a.example", 2],
      ["b.example", 1],
      ["a.example", 1],
    ]);
  });

  test("filters the log by host and by decision", async () => {
    mockServices();
    render(<NetworkSettings />, { wrapper: Providers });
    await screen.findByText("registry.npmjs.org");

    emit("NetworkLogAppended", {
      id: "l9",
      host: "api.anthropic.com",
      port: 443,
      timestamp: "2026-09-02T12:05:00Z",
      decision: "Allowed",
      aiProviderId: null,
    } satisfies NetworkLogEntry);
    await screen.findByText("api.anthropic.com");

    fireEvent.change(screen.getByLabelText("Filter the traffic log by host"), {
      target: { value: "npmjs" },
    });
    expect(trafficLog().queryByText("api.anthropic.com")).toBeNull();

    fireEvent.change(screen.getByLabelText("Filter the traffic log by host"), {
      target: { value: "" },
    });
    fireEvent.click(within(screen.getByRole("group", { name: "Decision" })).getByText("Allowed"));
    expect(trafficLog().queryByText("registry.npmjs.org")).toBeNull();
    expect(trafficLog().getByText("api.anthropic.com")).toBeTruthy();
  });

  test("a load failure is shown and cleared by the next successful load", async () => {
    mockServices();
    vi.spyOn(services.networkService, "getEntries")
      .mockRejectedValueOnce({ status: 500, message: "database unavailable" })
      .mockResolvedValue([github]);
    render(<NetworkSettings />, { wrapper: Providers });

    expect(await screen.findByText("database unavailable")).toBeTruthy();

    emit("NetworkPolicyChanged", {});
    await waitFor(() => expect(screen.queryByText("database unavailable")).toBeNull());
    expect(await screen.findByText(".github.com")).toBeTruthy();
  });

  test("leaving the page takes its three listeners off the shared hub", async () => {
    mockServices();
    const { unmount } = render(<NetworkSettings />, { wrapper: Providers });
    const events = ["NetworkPolicyChanged", "NetworkLogAppended", "NetworkLogCleared"];
    await waitFor(() => expect(events.map((e) => hub.handlers[e]?.size)).toEqual([1, 1, 1]));

    unmount();

    expect(events.map((e) => hub.handlers[e]?.size ?? 0)).toEqual([0, 0, 0]);
  });

  test("live-updates the log and the lists from the hub", async () => {
    mockServices();
    render(<NetworkSettings />, { wrapper: Providers });
    await screen.findByText("registry.npmjs.org");

    emit("NetworkLogAppended", {
      id: "l2",
      host: "api.anthropic.com",
      port: 443,
      timestamp: "2026-09-02T12:01:00Z",
      decision: "Allowed",
      aiProviderId: null,
    } satisfies NetworkLogEntry);
    expect(await screen.findByText("api.anthropic.com")).toBeTruthy();
    const rows = trafficLog().getAllByRole("row").slice(1);
    expect(rows[0].textContent).toContain("api.anthropic.com");

    vi.spyOn(services.networkService, "getLog").mockResolvedValue({ entries: [], hasMore: false });
    emit("NetworkLogCleared", {});
    expect(await screen.findByText(/no destinations recorded yet/i)).toBeTruthy();

    const getEntries = vi.spyOn(services.networkService, "getEntries").mockResolvedValue([github]);
    emit("NetworkPolicyChanged", {});
    await waitFor(() => expect(getEntries).toHaveBeenCalled());
    await waitFor(() => expect(screen.queryByText("evil.example")).toBeNull());
  });
});

describe("Network modes", () => {
  const modeCard = () => screen.getByText("Filter mode", { selector: "h3" }).closest("section")!;
  const offWarning = () => screen.queryAllByText(/reach any host/i);
  const confirmation = () => screen.queryByRole("dialog");
  const confirmButton = (dialog: HTMLElement) =>
    within(dialog)
      .getAllByRole("button")
      .find((b) => b.textContent !== "Cancel")!;

  const pressed = (name: string) => modeButton(name).getAttribute("aria-pressed") === "true";

  test("offers Off, Monitor, Whitelist and Blacklist", async () => {
    mockServices();
    render(<NetworkSettings />, { wrapper: Providers });
    await waitFor(() => expect(pressed("Monitor")).toBe(true));

    const names = within(screen.getByRole("group", { name: "Filter mode" }))
      .getAllByRole("button")
      .map((b) => b.textContent);
    expect(names).toEqual(["Off", "Monitor", "Whitelist", "Blacklist"]);
  });

  test("each mode explains itself in its own words", async () => {
    const texts: string[] = [];
    for (const mode of ["off", "monitor", "whitelist", "blacklist"]) {
      mockServices(enforced, mode);
      render(<NetworkSettings />, { wrapper: Providers });
      await waitFor(() => expect(pressed(mode[0].toUpperCase() + mode.slice(1))).toBe(true));
      texts.push(modeCard().textContent!);
      cleanup();
      vi.restoreAllMocks();
    }
    expect(new Set(texts).size).toBe(4);
  });

  test("choosing Off asks first; cancelling saves nothing and keeps the previous mode", async () => {
    mockServices(enforced, "monitor");
    const put = vi
      .spyOn(services.settingsService, "put")
      .mockResolvedValue({ key: services.NetworkSettingKeys.Mode, value: "off" });
    render(<NetworkSettings />, { wrapper: Providers });
    await waitFor(() => expect(pressed("Monitor")).toBe(true));

    fireEvent.click(modeButton("Off"));

    const dialog = await screen.findByRole("dialog");
    expect(dialog.textContent).toContain(
      "they connect directly and can reach any host, including your LAN and cloud metadata",
    );
    expect(dialog.textContent).toContain(
      "ILD's database, the WorkItem Server and the Kubernetes API",
    );
    expect(put).not.toHaveBeenCalled();

    fireEvent.click(within(dialog).getByRole("button", { name: "Cancel" }));

    await waitFor(() => expect(confirmation()).toBeNull());
    expect(put).not.toHaveBeenCalled();
    expect(pressed("Monitor")).toBe(true);
    expect(pressed("Off")).toBe(false);
  });

  test("confirming Off saves it", async () => {
    mockServices(enforced, "monitor");
    const put = vi
      .spyOn(services.settingsService, "put")
      .mockResolvedValue({ key: services.NetworkSettingKeys.Mode, value: "off" });
    render(<NetworkSettings />, { wrapper: Providers });
    await waitFor(() => expect(pressed("Monitor")).toBe(true));

    fireEvent.click(modeButton("Off"));
    fireEvent.click(confirmButton(await screen.findByRole("dialog")));

    await waitFor(() => expect(put).toHaveBeenCalledWith(services.NetworkSettingKeys.Mode, "off"));
    expect(put).toHaveBeenCalledTimes(1);
    await waitFor(() => expect(pressed("Off")).toBe(true));
    expect(confirmation()).toBeNull();
  });

  test("a refused save of Off reverts to the previous mode and shows the server message", async () => {
    mockServices(enforced, "whitelist");
    vi.spyOn(services.settingsService, "put").mockRejectedValue({
      status: 400,
      message: "network.mode could not be saved right now",
    });
    render(<NetworkSettings />, { wrapper: Providers });
    await waitFor(() => expect(pressed("Whitelist")).toBe(true));

    fireEvent.click(modeButton("Off"));
    fireEvent.click(confirmButton(await screen.findByRole("dialog")));

    await screen.findByText(/could not be saved right now/i);
    expect(pressed("Whitelist")).toBe(true);
    expect(pressed("Off")).toBe(false);
  });

  test("the other modes save without a question", async () => {
    mockServices(enforced, "off");
    const put = vi
      .spyOn(services.settingsService, "put")
      .mockResolvedValue({ key: services.NetworkSettingKeys.Mode, value: "monitor" });
    render(<NetworkSettings />, { wrapper: Providers });
    await waitFor(() => expect(pressed("Off")).toBe(true));

    for (const [button, value] of [
      ["Monitor", "monitor"],
      ["Whitelist", "whitelist"],
      ["Blacklist", "blacklist"],
    ]) {
      fireEvent.click(modeButton(button));
      await waitFor(() =>
        expect(put).toHaveBeenLastCalledWith(services.NetworkSettingKeys.Mode, value),
      );
      expect(confirmation()).toBeNull();
    }
  });

  test("a warning stays up while Off is the loaded mode, and not before the mode has loaded", async () => {
    mockServices(enforced, "off");
    let release: (v: { key: string; value: string }) => void = () => {};
    const real = vi.mocked(services.settingsService.get).getMockImplementation()!;
    vi.mocked(services.settingsService.get).mockImplementation((key: string) =>
      key === services.NetworkSettingKeys.Mode
        ? new Promise((resolve) => (release = resolve))
        : real(key),
    );
    render(<NetworkSettings />, { wrapper: Providers });
    await screen.findByLabelText("Network rules");
    expect(offWarning()).toHaveLength(0);

    release({ key: services.NetworkSettingKeys.Mode, value: "off" });

    await waitFor(() => expect(offWarning().length).toBeGreaterThan(0));
    // It is not the advisory banner's live region.
    expect(offWarning().every((el) => el.closest("[role=status]") === null)).toBe(true);
    expect(screen.queryByRole("status")).toBeNull();
  });

  test.each(["OFF", " Off "])(
    "a mode stored as %j is read as Off, as the backend reads it",
    async (stored) => {
      mockServices(enforced, stored);
      render(<NetworkSettings />, { wrapper: Providers });

      await waitFor(() => expect(pressed("Off")).toBe(true));
      expect(offWarning().length).toBeGreaterThan(0);
    },
  );

  test("no Off warning in a mode that has a proxy", async () => {
    mockServices(enforced, "monitor");
    render(<NetworkSettings />, { wrapper: Providers });
    await waitFor(() => expect(pressed("Monitor")).toBe(true));

    expect(offWarning()).toHaveLength(0);
  });

  test("says which changes apply to the next agent launch and which to the next connection", async () => {
    mockServices(enforced, "whitelist");
    render(<NetworkSettings />, { wrapper: Providers });
    await waitFor(() => expect(pressed("Whitelist")).toBe(true));

    const card = modeCard().textContent!;
    expect(card).toMatch(/next agent launch/i);
    expect(card).toMatch(/running agents keep/i);
    expect(card).toMatch(/next connection/i);
  });

  test.each(["monitor", "off"])(
    "%s shows no rule in effect and no rule marked as ignored",
    async (mode) => {
      mockServices(enforced, mode);
      render(<NetworkSettings />, { wrapper: Providers });
      await waitFor(() => expect(pressed(mode === "off" ? "Off" : "Monitor")).toBe(true));

      const rules = within(await screen.findByLabelText("Network rules"));
      expect(rules.getByText(".github.com")).toBeTruthy();
      expect(screen.queryAllByText("not in effect")).toHaveLength(0);
      expect(modeCard().textContent).not.toMatch(/\d+ rules? (is|are) in effect/i);
      const note = screen.getByText("Rules", { selector: "h3" }).closest("section")!.textContent!;
      expect(note).toMatch(/no rule is in effect/i);
      expect(note).toMatch(/logged/i);
    },
  );

  test("Off says agents connect directly, and in a container that the route is the run's and protected destinations do not apply", async () => {
    mockServices(enforced, "off");
    render(<NetworkSettings />, { wrapper: Providers });
    const contained = (await screen.findByText(/Network mode is Off/)).closest("div")!;
    expect(contained.textContent).toMatch(/connect directly/i);
    expect(contained.textContent).toMatch(/every process of that run/i);
    expect(contained.textContent).toMatch(/database, the WorkItem Server and the Kubernetes API/);
    expect(modeButton("Off").hasAttribute("disabled")).toBe(false);
    cleanup();

    mockServices({ ...enforced, enforcement: "unverified" }, "off");
    render(<NetworkSettings />, { wrapper: Providers });
    const unverified = (await screen.findByText(/Network mode is Off/)).closest("div")!;
    expect(unverified.textContent).toMatch(/database, the WorkItem Server and the Kubernetes API/);
    cleanup();

    mockServices(advisory, "off");
    render(<NetworkSettings />, { wrapper: Providers });
    const local = (await screen.findByText(/Network mode is Off/)).closest("div")!;
    expect(local.textContent).toMatch(/connect directly/i);
    expect(screen.getByText(/only forwards are logged/i)).toBeTruthy();
  });
});

describe("Direct routes", () => {
  test("lists the runs and the chats that have a direct route, whatever the mode is now", async () => {
    mockServices(
      {
        ...enforced,
        directRoutes: [
          { ownerId: "0123456789abcdef0123456789abcdef", chat: false },
          { ownerId: "00000000-0000-0000-0000-000000000000", chat: true },
        ],
      },
      "monitor",
    );
    render(<NetworkSettings />, { wrapper: Providers });

    const banner = (await screen.findByText(/Direct route:/)).closest("div")!;
    expect(banner.textContent).toContain("run 01234567");
    expect(banner.textContent).toContain("all chats");
  });

  test("says nothing when no run has one", async () => {
    mockServices(enforced, "monitor");
    render(<NetworkSettings />, { wrapper: Providers });
    await screen.findByLabelText("Network rules");

    expect(screen.queryByText(/Direct route:/)).toBeNull();
  });
});

describe("Editing a network forward", () => {
  const redis: NetworkForward = {
    ...postgres,
    id: "f2",
    name: "redis",
    host: "cache",
    port: 6379,
    localPort: 16379,
  };
  const field = (label: string) => screen.getByLabelText(label) as HTMLInputElement;
  const click = (name: string) => fireEvent.click(screen.getByRole("button", { name }));
  const startEditing = async (name = "postgres") => {
    fireEvent.click(await screen.findByRole("button", { name: `Edit the ${name} forward` }));
  };
  const type = (label: string, value: string) =>
    fireEvent.change(field(label), { target: { value } });

  test("saves changed values, trimmed and numeric, and shows the server's row in place", async () => {
    mockServices(enforced, "monitor", [postgres, redis]);
    const updated: NetworkForward = {
      ...postgres,
      name: "primary",
      host: "db.example",
      port: 5433,
      localPort: 15433,
    };
    const update = vi.spyOn(services.networkService, "updateForward").mockResolvedValue(updated);
    vi.spyOn(services.networkService, "getForwards")
      .mockResolvedValueOnce([postgres, redis])
      .mockResolvedValue([updated, redis]);
    render(<NetworkSettings />, { wrapper: Providers });

    await startEditing();
    expect(field("Name of the postgres forward").value).toBe("postgres");
    expect(field("Destination host of the postgres forward").value).toBe("postgres");
    expect(field("Destination port of the postgres forward").value).toBe("5432");
    expect(field("Local port of the postgres forward").value).toBe("15432");

    type("Name of the postgres forward", " primary ");
    type("Destination host of the postgres forward", " db.example ");
    type("Destination port of the postgres forward", "5433");
    type("Local port of the postgres forward", "15433");
    click("Save the postgres forward");

    await waitFor(() =>
      expect(update).toHaveBeenCalledWith("f1", {
        name: "primary",
        host: "db.example",
        port: 5433,
        localPort: 15433,
      }),
    );
    const table = await forwardTable();
    expect(await table.findByText("primary")).toBeTruthy();
    expect(table.getAllByText("db.example")[0]).toBeTruthy();
    expect(screen.queryByRole("button", { name: /^Save the / })).toBeNull();
    expect(screen.getByRole("button", { name: "Edit the primary forward" })).toBeTruthy();
    // The other row is untouched.
    expect(table.getByText("redis")).toBeTruthy();
    expect(update).toHaveBeenCalledTimes(1);
  });

  test("keeps the edits and shows the server's reason in the row when a save is refused, then saves the fix", async () => {
    mockServices(enforced, "monitor", [postgres, redis]);
    const fixed: NetworkForward = { ...postgres, localPort: 17000 };
    const update = vi
      .spyOn(services.networkService, "updateForward")
      .mockRejectedValueOnce({
        status: 400,
        message: "Local port 16379 already forwards to cache:6379",
      })
      .mockResolvedValue(fixed);
    render(<NetworkSettings />, { wrapper: Providers });

    await startEditing();
    type("Local port of the postgres forward", "16379");
    click("Save the postgres forward");

    const row = within(
      screen.getByRole("button", { name: "Save the postgres forward" }).closest("tr")!,
    );
    expect(await row.findByText(/already forwards to cache:6379/)).toBeTruthy();
    expect(field("Local port of the postgres forward").value).toBe("16379");
    expect(screen.getByRole("button", { name: "Save the postgres forward" })).toBeTruthy();

    type("Local port of the postgres forward", "17000");
    click("Save the postgres forward");

    await waitFor(() => expect(update).toHaveBeenCalledTimes(2));
    expect(update).toHaveBeenLastCalledWith("f1", {
      name: "postgres",
      host: "postgres",
      port: 5432,
      localPort: 17000,
    });
    await waitFor(() => expect(screen.queryByRole("button", { name: /^Save the / })).toBeNull());
    expect(screen.queryByText(/already forwards to cache/)).toBeNull();
  });

  test("cancel throws the edits away without sending anything, and they do not come back", async () => {
    mockServices();
    const update = vi.spyOn(services.networkService, "updateForward");
    render(<NetworkSettings />, { wrapper: Providers });

    await startEditing();
    type("Name of the postgres forward", "scribble");
    type("Local port of the postgres forward", "9");
    click("Cancel editing the postgres forward");

    const table = await forwardTable();
    expect(table.getByRole("button", { name: "Edit the postgres forward" })).toBeTruthy();
    expect(table.queryByText("scribble")).toBeNull();
    expect(screen.queryByLabelText("Name of the postgres forward")).toBeNull();

    await startEditing();
    expect(field("Name of the postgres forward").value).toBe("postgres");
    expect(field("Local port of the postgres forward").value).toBe("15432");
    expect(update).not.toHaveBeenCalled();
  });

  test("will not save an incomplete draft, by button or by Enter, and says why for ports", async () => {
    mockServices();
    const update = vi.spyOn(services.networkService, "updateForward");
    render(<NetworkSettings />, { wrapper: Providers });
    await startEditing();
    const save = () =>
      screen.getByRole("button", { name: "Save the postgres forward" }) as HTMLButtonElement;

    type("Name of the postgres forward", "   ");
    expect(save().disabled).toBe(true);
    fireEvent.keyDown(field("Name of the postgres forward"), { key: "Enter" });
    type("Name of the postgres forward", "postgres");
    type("Destination host of the postgres forward", "");
    expect(save().disabled).toBe(true);
    type("Destination host of the postgres forward", "postgres");
    expect(save().disabled).toBe(false);

    type("Local port of the postgres forward", "1e3");
    expect(save().disabled).toBe(true);
    expect(screen.getByText(/whole numbers between 1 and 65535/i)).toBeTruthy();
    fireEvent.keyDown(field("Local port of the postgres forward"), { key: "Enter" });
    type("Destination port of the postgres forward", "70000");
    expect(save().disabled).toBe(true);

    expect(update).not.toHaveBeenCalled();
  });

  test("Enter saves a complete draft, and a second Save while one is in flight sends nothing", async () => {
    mockServices();
    let finish: (f: NetworkForward) => void = () => {};
    const update = vi
      .spyOn(services.networkService, "updateForward")
      .mockReturnValue(new Promise<NetworkForward>((resolve) => (finish = resolve)));
    render(<NetworkSettings />, { wrapper: Providers });
    await startEditing();

    type("Name of the postgres forward", "primary");
    fireEvent.keyDown(field("Name of the postgres forward"), { key: "Enter" });
    fireEvent.keyDown(field("Name of the postgres forward"), { key: "Enter" });
    const save = screen.getByRole("button", { name: "Save the postgres forward" });
    fireEvent.click(save);

    expect(update).toHaveBeenCalledTimes(1);
    finish({ ...postgres, name: "primary" });
    expect(await (await forwardTable()).findByText("primary")).toBeTruthy();
  });

  test("a live refresh while a row is being edited does not discard its edits or touch the add form", async () => {
    mockServices(enforced, "monitor", [postgres, redis]);
    render(<NetworkSettings />, { wrapper: Providers });
    fireEvent.change(await screen.findByLabelText("Name"), { target: { value: "draft-add" } });

    await startEditing("redis");
    type("Name of the redis forward", "cache-edit");
    const getForwards = vi
      .spyOn(services.networkService, "getForwards")
      .mockResolvedValue([postgres, { ...redis, decision: "Blocked" }]);
    emit("NetworkPolicyChanged", {});

    await waitFor(() => expect(getForwards).toHaveBeenCalled());
    await (await forwardTable()).findByText("Host not allowed by current mode");
    expect(field("Name of the redis forward").value).toBe("cache-edit");
    expect((screen.getByLabelText("Name") as HTMLInputElement).value).toBe("draft-add");
    // Only the edited row is in edit mode.
    expect(screen.queryByLabelText("Name of the postgres forward")).toBeNull();
    expect(screen.getByRole("button", { name: "Edit the postgres forward" })).toBeTruthy();
  });

  test("a list read that a save overtakes is read again, so a forward added elsewhere still appears", async () => {
    mockServices(enforced, "monitor", [postgres]);
    const updated: NetworkForward = { ...postgres, name: "primary" };
    vi.spyOn(services.networkService, "updateForward").mockResolvedValue(updated);
    render(<NetworkSettings />, { wrapper: Providers });
    await startEditing();

    let finishRead: (f: NetworkForward[]) => void = () => {};
    const getForwards = vi
      .spyOn(services.networkService, "getForwards")
      .mockReturnValueOnce(new Promise<NetworkForward[]>((resolve) => (finishRead = resolve)))
      .mockResolvedValue([updated, redis]);
    emit("NetworkPolicyChanged", {});
    await waitFor(() => expect(getForwards).toHaveBeenCalled());
    const reads = getForwards.mock.calls.length;
    type("Name of the postgres forward", "primary");
    click("Save the postgres forward");

    expect(await (await forwardTable()).findByText("redis")).toBeTruthy();
    await act(async () => finishRead([postgres]));
    expect(getForwards).toHaveBeenCalledTimes(reads + 1);
    expect((await forwardTable()).getByText("redis")).toBeTruthy();
    expect((await forwardTable()).getByText("primary")).toBeTruthy();
  });
});

describe("Editing a network rule", () => {
  const field = (label: string) => screen.getByLabelText(label) as HTMLInputElement;
  const click = (name: string) => fireEvent.click(screen.getByRole("button", { name }));
  const startEditing = async (name = "Edit .github.com on the whitelist") => {
    fireEvent.click(await screen.findByRole("button", { name }));
  };
  const type = (label: string, value: string) =>
    fireEvent.change(field(label), { target: { value } });
  const rules = () => within(screen.getByLabelText("Network rules"));
  const saveButton = () =>
    screen.getByRole("button", { name: "Save the .github.com rule" }) as HTMLButtonElement;

  test("shows the saved rule's values and leaves the other rows and the add form alone", async () => {
    mockServices();
    render(<NetworkSettings />, { wrapper: Providers });

    await startEditing("Edit evil.example on the blacklist");

    expect(field("Host pattern of the evil.example rule").value).toBe("evil.example");
    expect(field("Scope of the evil.example rule").value).toBe("p1");
    const kind = within(screen.getByRole("group", { name: "Kind of the evil.example rule" }));
    expect(kind.getByRole("button", { name: "Block" }).getAttribute("aria-pressed")).toBe("true");
    expect(kind.getByRole("button", { name: "Allow" }).getAttribute("aria-pressed")).toBe("false");
    expect(screen.getByRole("button", { name: "Save the evil.example rule" })).toBeTruthy();
    expect(
      screen.getByRole("button", { name: "Cancel editing the evil.example rule" }),
    ).toBeTruthy();
    expect(screen.getByText(/matches evil\.example exactly/)).toBeTruthy();
    // The other rule is still read-only, and the add form keeps its own inputs.
    expect(screen.getByRole("button", { name: "Edit .github.com on the whitelist" })).toBeTruthy();
    expect(screen.queryByLabelText("Host pattern of the .github.com rule")).toBeNull();
    expect((screen.getByLabelText("Host pattern") as HTMLInputElement).value).toBe("");
    expect(screen.getByLabelText("Scope for the new rule")).toBeTruthy();
  });

  test("saves a changed host, kind and scope, and shows the server's row in place", async () => {
    mockServices();
    const updated: NetworkPolicyEntry = {
      ...github,
      host: ".example.com",
      listKind: "Blacklist",
      aiProviderId: "p1",
    };
    const update = vi.spyOn(services.networkService, "updateEntry").mockResolvedValue(updated);
    render(<NetworkSettings />, { wrapper: Providers });

    await startEditing();
    type("Host pattern of the .github.com rule", "*.Example.com");
    fireEvent.click(
      within(screen.getByRole("group", { name: "Kind of the .github.com rule" })).getByRole(
        "button",
        { name: "Block" },
      ),
    );
    type("Scope of the .github.com rule", "p1");
    click("Save the .github.com rule");

    await waitFor(() =>
      expect(update).toHaveBeenCalledWith("e1", {
        host: "*.Example.com",
        listKind: "Blacklist",
        aiProviderId: "p1",
      }),
    );
    expect(await rules().findByText(".example.com")).toBeTruthy();
    expect(rules().queryByText(".github.com")).toBeNull();
    expect(screen.queryByRole("button", { name: /^Save the / })).toBeNull();
    expect(screen.getByRole("button", { name: "Edit .example.com on the blacklist" })).toBeTruthy();
    expect(update).toHaveBeenCalledTimes(1);
  });

  test("sends null for All providers when a scoped rule is widened", async () => {
    mockServices();
    const widened: NetworkPolicyEntry = { ...evil, aiProviderId: null };
    const update = vi.spyOn(services.networkService, "updateEntry").mockResolvedValue(widened);
    render(<NetworkSettings />, { wrapper: Providers });

    await startEditing("Edit evil.example on the blacklist");
    type("Scope of the evil.example rule", "");
    click("Save the evil.example rule");

    await waitFor(() =>
      expect(update).toHaveBeenCalledWith("e2", {
        host: "evil.example",
        listKind: "Blacklist",
        aiProviderId: null,
      }),
    );
  });

  test("a rule saved so that it no longer matches the active kind filter drops out of view", async () => {
    mockServices();
    const flipped: NetworkPolicyEntry = { ...github, listKind: "Blacklist" };
    vi.spyOn(services.networkService, "updateEntry").mockResolvedValue(flipped);
    render(<NetworkSettings />, { wrapper: Providers });
    await screen.findByText("evil.example");
    fireEvent.click(
      within(screen.getByRole("group", { name: "Rule kind filter" })).getByRole("button", {
        name: "Allow",
      }),
    );

    await startEditing();
    fireEvent.click(
      within(screen.getByRole("group", { name: "Kind of the .github.com rule" })).getByRole(
        "button",
        { name: "Block" },
      ),
    );
    click("Save the .github.com rule");

    await waitFor(() => expect(rules().queryByText(".github.com")).toBeNull());
  });

  test("keeps the edits and shows the server's reason in the row when a save is refused, then saves the fix", async () => {
    mockServices();
    const fixed: NetworkPolicyEntry = { ...github, host: "api.example.com" };
    const update = vi
      .spyOn(services.networkService, "updateEntry")
      .mockRejectedValueOnce({
        status: 400,
        message: "A whitelist rule for evil.example already exists for this scope",
      })
      .mockResolvedValue(fixed);
    render(<NetworkSettings />, { wrapper: Providers });

    await startEditing();
    type("Host pattern of the .github.com rule", "evil.example");
    click("Save the .github.com rule");

    const row = within(saveButton().closest("tr")!);
    expect(await row.findByText(/rule for evil\.example already exists/)).toBeTruthy();
    expect(field("Host pattern of the .github.com rule").value).toBe("evil.example");
    expect(saveButton().disabled).toBe(false);

    type("Host pattern of the .github.com rule", "api.example.com");
    click("Save the .github.com rule");

    await waitFor(() => expect(update).toHaveBeenCalledTimes(2));
    expect(update).toHaveBeenLastCalledWith("e1", {
      host: "api.example.com",
      listKind: "Whitelist",
      aiProviderId: null,
    });
    await waitFor(() => expect(screen.queryByRole("button", { name: /^Save the / })).toBeNull());
    expect(screen.queryByText(/already exists/)).toBeNull();
    expect(await rules().findByText("api.example.com")).toBeTruthy();
  });

  test("cancel throws the edits away without sending anything, and they do not come back", async () => {
    mockServices();
    const update = vi.spyOn(services.networkService, "updateEntry");
    render(<NetworkSettings />, { wrapper: Providers });

    await startEditing();
    type("Host pattern of the .github.com rule", "scribble.example");
    fireEvent.click(
      within(screen.getByRole("group", { name: "Kind of the .github.com rule" })).getByRole(
        "button",
        { name: "Block" },
      ),
    );
    type("Scope of the .github.com rule", "p1");
    click("Cancel editing the .github.com rule");

    expect(rules().getByText(".github.com")).toBeTruthy();
    expect(rules().queryByText("scribble.example")).toBeNull();
    expect(screen.queryByLabelText("Host pattern of the .github.com rule")).toBeNull();

    await startEditing();
    expect(field("Host pattern of the .github.com rule").value).toBe(".github.com");
    expect(field("Scope of the .github.com rule").value).toBe("");
    expect(
      within(screen.getByRole("group", { name: "Kind of the .github.com rule" }))
        .getByRole("button", { name: "Allow" })
        .getAttribute("aria-pressed"),
    ).toBe("true");
    expect(update).not.toHaveBeenCalled();
  });

  test("will not save a blank host, by button or by Enter, and Enter saves a non-blank one once", async () => {
    mockServices();
    let finish: (e: NetworkPolicyEntry) => void = () => {};
    const update = vi
      .spyOn(services.networkService, "updateEntry")
      .mockReturnValue(new Promise<NetworkPolicyEntry>((resolve) => (finish = resolve)));
    render(<NetworkSettings />, { wrapper: Providers });
    await startEditing();

    type("Host pattern of the .github.com rule", "   ");
    expect(saveButton().disabled).toBe(true);
    fireEvent.keyDown(field("Host pattern of the .github.com rule"), { key: "Enter" });
    expect(update).not.toHaveBeenCalled();
    expect(within(saveButton().closest("tr")!).queryByText(/matches/)).toBeNull();

    type("Host pattern of the .github.com rule", ".github.io");
    expect(
      within(saveButton().closest("tr")!).getByText(/matches github\.io and every subdomain/),
    ).toBeTruthy();
    fireEvent.keyDown(field("Host pattern of the .github.com rule"), { key: "Enter" });
    fireEvent.keyDown(field("Host pattern of the .github.com rule"), { key: "Enter" });
    fireEvent.click(saveButton());

    expect(update).toHaveBeenCalledTimes(1);
    finish({ ...github, host: ".github.io" });
    expect(await rules().findByText(".github.io")).toBeTruthy();
  });

  test("a rule not in effect is drawn faded, but not while it is being edited", async () => {
    mockServices(enforced, "blacklist");
    render(<NetworkSettings />, { wrapper: Providers });
    await screen.findByText(".github.com");
    const row = rules().getByText(".github.com").closest("tr")!;
    expect(row.className).toContain("net-row-idle");

    await startEditing();

    expect(field("Host pattern of the .github.com rule").closest("tr")!.className).not.toContain(
      "net-row-idle",
    );
  });

  test("a live refresh while a rule is being edited does not discard its edits", async () => {
    mockServices();
    render(<NetworkSettings />, { wrapper: Providers });

    await startEditing();
    type("Host pattern of the .github.com rule", "draft.example");
    const getEntries = vi
      .spyOn(services.networkService, "getEntries")
      .mockResolvedValue([github, { ...evil, host: "evil.test" }]);
    emit("NetworkPolicyChanged", {});

    await waitFor(() => expect(getEntries).toHaveBeenCalled());
    expect(await rules().findByText("evil.test")).toBeTruthy();
    expect(field("Host pattern of the .github.com rule").value).toBe("draft.example");
    expect(screen.queryByLabelText("Host pattern of the evil.test rule")).toBeNull();
  });

  test("a list read that a save overtakes is read again, so a rule added elsewhere still appears", async () => {
    mockServices();
    const updated: NetworkPolicyEntry = { ...github, host: ".github.io" };
    const added: NetworkPolicyEntry = { ...evil, id: "e3", host: "added.example" };
    vi.spyOn(services.networkService, "updateEntry").mockResolvedValue(updated);
    render(<NetworkSettings />, { wrapper: Providers });
    await startEditing();

    let finishRead: (e: NetworkPolicyEntry[]) => void = () => {};
    const getEntries = vi
      .spyOn(services.networkService, "getEntries")
      .mockReturnValueOnce(new Promise<NetworkPolicyEntry[]>((resolve) => (finishRead = resolve)))
      .mockResolvedValue([updated, evil, added]);
    emit("NetworkPolicyChanged", {});
    await waitFor(() => expect(getEntries).toHaveBeenCalled());
    const reads = getEntries.mock.calls.length;
    type("Host pattern of the .github.com rule", ".github.io");
    click("Save the .github.com rule");

    expect(await rules().findByText("added.example")).toBeTruthy();
    await act(async () => finishRead([github, evil]));
    expect(getEntries).toHaveBeenCalledTimes(reads + 1);
    expect(rules().getByText(".github.io")).toBeTruthy();
    expect(rules().queryByText(".github.com")).toBeNull();
    expect(rules().getByText("added.example")).toBeTruthy();
  });

  test("a list read that a removal overtakes does not bring the removed rule back", async () => {
    mockServices();
    vi.spyOn(services.networkService, "deleteEntry").mockResolvedValue(undefined);
    render(<NetworkSettings />, { wrapper: Providers });
    await screen.findByText("evil.example");

    let finishRead: (e: NetworkPolicyEntry[]) => void = () => {};
    const getEntries = vi
      .spyOn(services.networkService, "getEntries")
      .mockReturnValueOnce(new Promise<NetworkPolicyEntry[]>((resolve) => (finishRead = resolve)))
      .mockResolvedValue([github]);
    emit("NetworkPolicyChanged", {});
    await waitFor(() => expect(getEntries).toHaveBeenCalled());
    const reads = getEntries.mock.calls.length;
    click("Remove evil.example from the blacklist");

    await waitFor(() => expect(rules().queryByText("evil.example")).toBeNull());
    await act(async () => finishRead([github, evil]));
    expect(getEntries).toHaveBeenCalledTimes(reads + 1);
    expect(rules().queryByText("evil.example")).toBeNull();
    expect(rules().getByText(".github.com")).toBeTruthy();
  });
});

describe("Paging and filtering the traffic log", () => {
  const click = (name: string) => fireEvent.click(screen.getByRole("button", { name }));

  const row = (
    id: string,
    host: string,
    extra: Partial<NetworkLogEntry> = {},
  ): NetworkLogEntry => ({
    ...npmLine,
    id,
    host,
    ...extra,
  });

  const renderAt = (search = "") =>
    render(<NetworkSettings />, {
      wrapper: ({ children }) => (
        <MemoryRouter initialEntries={[`/settings/network${search}`]}>
          <WorkItemHubProvider>{children}</WorkItemHubProvider>
        </MemoryRouter>
      ),
    });

  test("Load older asks for the page behind the oldest row shown and appends it", async () => {
    mockServices();
    const getLog = vi
      .spyOn(services.networkService, "getLog")
      .mockResolvedValueOnce({
        entries: [
          row("n2", "newer.example", { timestamp: "2026-09-02T12:05:00Z" }),
          row("n1", "mid.example"),
        ],
        hasMore: true,
      })
      .mockResolvedValueOnce({
        entries: [row("o1", "older.example", { timestamp: "2026-09-02T08:00:00Z" })],
        hasMore: false,
      });
    renderAt();
    await screen.findByText("mid.example");

    click("Load older");

    expect(await screen.findByText("older.example")).toBeTruthy();
    expect(getLog).toHaveBeenLastCalledWith(
      expect.objectContaining({ before: { timestamp: "2026-09-02T12:00:00Z", id: "n1" } }),
    );
    expect(screen.getByText("newer.example")).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Load older" })).toBeNull();
  });

  test("a live row still goes on top after older rows were loaded, and the loaded rows stay", async () => {
    mockServices();
    vi.spyOn(services.networkService, "getLog")
      .mockResolvedValueOnce({ entries: [row("n1", "mid.example")], hasMore: true })
      .mockResolvedValueOnce({
        entries: [row("o1", "older.example", { timestamp: "2026-09-02T08:00:00Z" })],
        hasMore: false,
      });
    renderAt();
    await screen.findByText("mid.example");
    click("Load older");
    await screen.findByText("older.example");

    emit("NetworkLogAppended", row("live1", "live.example", { timestamp: "2026-09-02T13:00:00Z" }));

    const hosts = (await trafficLog().findByText("live.example")).closest("tbody")!;
    expect(
      within(hosts)
        .getAllByRole("row")
        .map((r) => r.textContent),
    ).toEqual([
      expect.stringContaining("live.example"),
      expect.stringContaining("mid.example"),
      expect.stringContaining("older.example"),
    ]);
  });

  test("the filters in the URL reach the service and narrow the live rows", async () => {
    mockServices();
    const getLog = vi.spyOn(services.networkService, "getLog").mockResolvedValue({
      entries: [row("r1", "run.example", { runId: "run-1" })],
      hasMore: false,
    });
    renderAt("?runId=run-1");
    await screen.findByText("run.example");

    expect(getLog).toHaveBeenCalledWith(expect.objectContaining({ runId: "run-1" }));
    emit("NetworkLogAppended", row("x1", "other-run.example", { runId: "run-2" }));
    emit("NetworkLogAppended", row("x2", "no-owner.example"));
    emit("NetworkLogAppended", row("x3", "same-run.example", { runId: "run-1" }));

    expect(await screen.findByText("same-run.example")).toBeTruthy();
    expect(screen.queryByText("other-run.example")).toBeNull();
    expect(screen.queryByText("no-owner.example")).toBeNull();
  });

  test("the chat filter narrows by chat and removing its chip reads the log again", async () => {
    mockServices();
    const getLog = vi.spyOn(services.networkService, "getLog").mockResolvedValue({
      entries: [row("c1", "chat.example", { chatSessionId: "chat-1" })],
      hasMore: false,
    });
    renderAt("?chatId=chat-1");
    await screen.findByText("chat.example");
    expect(getLog).toHaveBeenCalledWith(expect.objectContaining({ chatId: "chat-1" }));
    emit("NetworkLogAppended", row("x1", "other-chat.example", { chatSessionId: "chat-2" }));

    click("Remove the chat filter chat-1");

    await waitFor(() =>
      expect(getLog).toHaveBeenLastCalledWith(expect.objectContaining({ chatId: undefined })),
    );
    expect(screen.queryByText("other-chat.example")).toBeNull();
  });

  test("the work item filter reads from the top and takes live rows of that item only", async () => {
    mockServices();
    const getLog = vi.spyOn(services.networkService, "getLog").mockResolvedValue({
      entries: [row("w1", "item.example", { runId: "run-1", workItemId: "WI-7" })],
      hasMore: false,
    });
    renderAt("?workItemId=WI-7");
    await screen.findByText("item.example");
    expect(getLog).toHaveBeenCalledWith(expect.objectContaining({ workItemId: "WI-7" }));

    emit(
      "NetworkLogAppended",
      row("x1", "foreign.example", { runId: "run-2", workItemId: "WI-8" }),
    );
    emit("NetworkLogAppended", row("x2", "no-owner.example"));
    emit("NetworkLogAppended", row("x3", "member.example", { runId: "run-9", workItemId: "WI-7" }));

    expect(await screen.findByText("member.example")).toBeTruthy();
    expect(screen.queryByText("foreign.example")).toBeNull();
    expect(screen.queryByText("no-owner.example")).toBeNull();
  });

  test("typing a work item id sets the filter and reloads the log, without Enter", async () => {
    mockServices();
    const getLog = vi.spyOn(services.networkService, "getLog");
    renderAt();
    await screen.findByText("registry.npmjs.org");

    const input = screen.getByLabelText("Filter the traffic log by work item");
    for (const typed of ["W", "WI", "WI-", "WI-3", "WI-3 "])
      fireEvent.change(input, { target: { value: typed } });

    await waitFor(() =>
      expect(getLog).toHaveBeenLastCalledWith(expect.objectContaining({ workItemId: "WI-3" })),
    );
    expect((input as HTMLInputElement).value).toBe("WI-3 ");
  });

  test.each([
    ["typed", [["WI-7"]]],
    ["typed, deleted and typed again before the URL follows", [["W", ""], ["W"]]],
  ])("a link from elsewhere replaces what was %s in the work item filter", async (_, bursts) => {
    mockServices();
    render(<NetworkSettings />, {
      wrapper: ({ children }) => (
        <MemoryRouter initialEntries={["/settings/network"]}>
          <Link to="/settings/network">Network</Link>
          <WorkItemHubProvider>{children}</WorkItemHubProvider>
        </MemoryRouter>
      ),
    });
    const input = screen.getByLabelText<HTMLInputElement>("Filter the traffic log by work item");
    // The URL sees only where each burst ends.
    for (const burst of bursts)
      act(() => {
        for (const value of burst) fireEvent.change(input, { target: { value } });
      });

    fireEvent.click(screen.getByRole("link", { name: "Network" }));

    await waitFor(() => expect(input.value).toBe(""));
  });

  test("a live row arriving as Load older resolves keeps both the older rows and the live row", async () => {
    mockServices();
    let finish: (page: { entries: NetworkLogEntry[]; hasMore: boolean }) => void = () => {};
    vi.spyOn(services.networkService, "getLog")
      .mockResolvedValueOnce({ entries: [row("n1", "mid.example")], hasMore: true })
      .mockReturnValueOnce(new Promise((resolve) => (finish = resolve)));
    renderAt();
    await screen.findByText("mid.example");
    click("Load older");

    await act(async () => {
      finish({
        entries: [row("o1", "older.example", { timestamp: "2026-09-02T08:00:00Z" })],
        hasMore: false,
      });
      emit(
        "NetworkLogAppended",
        row("live1", "live.example", { timestamp: "2026-09-02T13:00:00Z" }),
      );
    });

    expect(await screen.findByText("older.example")).toBeTruthy();
    expect(screen.getByText("live.example")).toBeTruthy();
    expect(screen.getByText("mid.example")).toBeTruthy();
  });

  test("rows pushed off a short first page can still be reached with Load older", async () => {
    mockServices();
    const first = Array.from({ length: 150 }, (_, i) =>
      row(`f${i}`, `f${i}.example`, {
        timestamp: `2026-09-02T12:00:${String(59 - (i % 60)).padStart(2, "0")}Z`,
      }),
    );
    const getLog = vi
      .spyOn(services.networkService, "getLog")
      .mockResolvedValueOnce({ entries: first, hasMore: false })
      .mockResolvedValueOnce({ entries: [first[149]], hasMore: false });
    renderAt();
    await screen.findByText("f0.example");
    expect(screen.queryByRole("button", { name: "Load older" })).toBeNull();

    for (let i = 0; i < 60; i++) emit("NetworkLogAppended", row(`live${i}`, `live${i}.example`));

    await screen.findByText("live59.example");
    fireEvent.click(await screen.findByRole("button", { name: "Load older" }));
    await waitFor(() => expect(getLog).toHaveBeenCalledTimes(2));
    expect(await screen.findByText("f149.example")).toBeTruthy();
  });

  test("a live row arriving while Load older is in flight trims nothing", async () => {
    mockServices();
    const full = Array.from({ length: 200 }, (_, i) =>
      row(`f${i}`, `f${i}.example`, {
        timestamp: new Date(Date.UTC(2026, 8, 2, 12, 0, 0) - i * 1000).toISOString(),
      }),
    );
    let finish: (page: { entries: NetworkLogEntry[]; hasMore: boolean }) => void = () => {};
    vi.spyOn(services.networkService, "getLog")
      .mockResolvedValueOnce({ entries: full, hasMore: true })
      .mockReturnValueOnce(new Promise((resolve) => (finish = resolve)));
    renderAt();
    await screen.findByText("f199.example");
    fireEvent.click(await screen.findByRole("button", { name: "Load older" }));

    await act(async () => {
      emit("NetworkLogAppended", row("live1", "live.example"));
    });
    await act(async () => {
      finish({ entries: [row("o1", "older.example")], hasMore: false });
    });

    expect(await screen.findByText("older.example")).toBeTruthy();
    expect(screen.getByText("live.example")).toBeTruthy();
    expect(screen.getByText("f199.example")).toBeTruthy();
  });

  const fullPage = () =>
    Array.from({ length: 200 }, (_, i) =>
      row(`f${i}`, `f${i}.example`, {
        timestamp: new Date(Date.UTC(2026, 8, 2, 12, 0, 0) - i * 1000).toISOString(),
      }),
    );

  test("a failed Load older keeps trimming live rows to the first page", async () => {
    mockServices();
    vi.spyOn(services.networkService, "getLog")
      .mockResolvedValueOnce({ entries: fullPage(), hasMore: true })
      .mockRejectedValueOnce(new Error("nope"));
    renderAt();
    await screen.findByText("f199.example");
    click("Load older");
    await screen.findByText("nope");

    await act(async () => {
      emit("NetworkLogAppended", row("live1", "live.example"));
    });

    expect(screen.getByText("live.example")).toBeTruthy();
    expect(screen.queryByText("f199.example")).toBeNull();
  });

  test("a refresh while Load older is running drops the older page it brings", async () => {
    mockServices();
    let finishOlder: (page: { entries: NetworkLogEntry[]; hasMore: boolean }) => void = () => {};
    vi.spyOn(services.networkService, "getLog")
      .mockResolvedValueOnce({ entries: fullPage(), hasMore: true })
      .mockReturnValueOnce(new Promise((resolve) => (finishOlder = resolve)))
      .mockResolvedValueOnce({ entries: [row("fresh", "fresh.example")], hasMore: false });
    renderAt();
    await screen.findByText("f199.example");
    click("Load older");

    await act(async () => {
      emit("NetworkLogCleared", {});
    });
    await screen.findByText("fresh.example");
    await act(async () => {
      finishOlder({ entries: [row("o1", "older.example")], hasMore: false });
    });

    expect(screen.queryByText("older.example")).toBeNull();
    expect(screen.getByText("fresh.example")).toBeTruthy();
    expect(screen.queryByText("f199.example")).toBeNull();
  });

  test("Load older does not cancel a refresh that is running", async () => {
    mockServices();
    let finishRefresh: (page: { entries: NetworkLogEntry[]; hasMore: boolean }) => void = () => {};
    vi.spyOn(services.networkService, "getLog")
      .mockResolvedValueOnce({ entries: fullPage(), hasMore: true })
      .mockReturnValueOnce(new Promise((resolve) => (finishRefresh = resolve)))
      .mockResolvedValueOnce({ entries: [row("o1", "older.example")], hasMore: false });
    renderAt();
    await screen.findByText("f199.example");

    await act(async () => {
      emit("NetworkLogCleared", {});
    });
    click("Load older");
    await act(async () => {
      finishRefresh({ entries: [row("fresh", "fresh.example")], hasMore: false });
    });

    expect(await screen.findByText("fresh.example")).toBeTruthy();
    expect(screen.queryByText("f199.example")).toBeNull();
  });

  test("a work item filter matches a live row whatever its case", async () => {
    mockServices();
    renderAt("?workItemId=wi-838");
    await screen.findByText("registry.npmjs.org");

    await act(async () => {
      emit("NetworkLogAppended", row("live1", "live.example", { workItemId: "WI-838" }));
    });

    expect(screen.getByText("live.example")).toBeTruthy();
  });

  test("a row from another day shows its date", async () => {
    mockServices();
    renderAt();
    await screen.findByText("registry.npmjs.org");

    expect(
      trafficLog().getAllByText(new Date(npmLine.timestamp).toLocaleDateString(), { exact: false })
        .length,
    ).toBeGreaterThan(0);
  });

  test("a reconnect reads the first page again", async () => {
    mockServices();
    const getLog = vi
      .spyOn(services.networkService, "getLog")
      .mockResolvedValue({ entries: [npmLine], hasMore: false });
    const { rerender } = renderAt();
    await screen.findByText("registry.npmjs.org");
    const reads = getLog.mock.calls.length;

    await hub.changeState("reconnecting");
    rerender(<NetworkSettings />);
    await hub.changeState("connected");
    rerender(<NetworkSettings />);

    await waitFor(() => expect(getLog.mock.calls.length).toBe(reads + 1));
  });
});

describe("formatWhen", () => {
  const now = new Date(2026, 8, 2, 15, 0, 0);

  test("shows only the time for today", () => {
    const at = new Date(2026, 8, 2, 8, 30, 0);
    expect(formatWhen(at.toISOString(), now)).toBe(at.toLocaleTimeString());
  });

  test("adds the date for another day", () => {
    const at = new Date(2026, 8, 1, 8, 30, 0);
    expect(formatWhen(at.toISOString(), now)).toBe(
      `${at.toLocaleDateString()} ${at.toLocaleTimeString()}`,
    );
  });
});
