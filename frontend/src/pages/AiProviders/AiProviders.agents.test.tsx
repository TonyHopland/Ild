import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter } from "react-router";
import AiProviders from "./index";
import { reply, stubFetch } from "../../test-support";
import { makeAgent } from "../../test-fixtures/aiAgents";
import { ConfigFieldType } from "../../types";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const provider = {
  id: "ai-1",
  name: "Claude",
  type: "claude-code",
  baseUrl: "",
  apiKey: "",
  model: "opus",
  parallelism: 3,
  customMcpServersJson: '{"docs":{"command":"docs"}}',
  createdAt: "2026-01-01T00:00:00Z",
};

const field = (name: string, label: string) => ({
  name,
  label,
  type: ConfigFieldType.Textarea,
  required: false,
  defaultValue: null,
  description: "",
  options: null,
});

const opus = makeAgent({
  id: "ai-1",
  aiProviderId: "ai-1",
  name: "Opus",
  providerName: "Claude",
  effectiveModel: "opus",
  isDefault: true,
  tags: ["Fast"],
});

const sonnet = makeAgent({
  id: "a-2",
  aiProviderId: "ai-1",
  name: "Sonnet",
  providerName: "Claude",
  model: "sonnet",
  effectiveModel: "sonnet",
});

type Call = ReturnType<typeof stubFetch>[number];

/** Answers a call in the backend's place when it returns something. */
type Override = (call: Call) => Response | undefined;

const refusing =
  (body: object): Override =>
  ({ method, path }) =>
    method !== "GET" && !path.toLowerCase().endsWith("/preview") ? reply(400, body) : undefined;

/** A stand-in backend whose preview only adds the own servers to the provider's, by name. */
function serve(override?: Override) {
  const calls = stubFetch((call) => {
    const answered = override?.(call);
    if (answered) return answered;
    const { method, path, body } = call;
    const lower = path.toLowerCase();
    if (lower.endsWith("/config-schema"))
      return reply(200, [
        field("customMcpServersJson", "Custom MCP servers (JSON)"),
        field("extraArgs", "Extra CLI arguments"),
      ]);
    if (lower.endsWith("/agentadapters"))
      return reply(200, [{ type: "claude-code", modelSupport: "Optional", cliAuth: null }]);
    if (method === "GET" && lower.endsWith("/aiproviders")) return reply(200, [provider]);
    if (method === "GET" && lower.endsWith("/aiagents")) return reply(200, [opus, sonnet]);
    if (lower.endsWith("/aiagents/preview")) {
      const own = body as Record<string, string>;
      return reply(200, {
        model: own.model || "opus",
        customMcpServersJson: JSON.stringify({
          ...JSON.parse(provider.customMcpServersJson),
          ...JSON.parse(own.customMcpServersJson || "{}"),
        }),
        extraArgs: own.extraArgs || null,
        opencodeConfigJson: null,
        problems: [],
      });
    }
    return reply(200, {});
  });
  render(
    <MemoryRouter>
      <AiProviders />
    </MemoryRouter>,
  );
  const writes = (method: string, end: string) =>
    calls.filter((c) => c.method === method && c.path.toLowerCase().endsWith(end));
  return { calls, writes };
}

const row = async (name: string) => within(await screen.findByRole("group", { name }));

const setting = (name: string) => within(screen.getByRole("group", { name }));

async function openNewAgent() {
  fireEvent.click(await screen.findByRole("button", { name: "+ Add agent" }));
  await screen.findByRole("group", { name: "Custom MCP servers (JSON)" });
}

async function editAgent(name: string) {
  fireEvent.click((await row(name)).getByRole("button", { name: "Edit" }));
  await screen.findByRole("group", { name: "Custom MCP servers (JSON)" });
}

describe("agents on the AI Providers page", () => {
  test("lists each agent under its provider with its model, tags and default mark", async () => {
    serve();

    const card = within(await screen.findByRole("region", { name: "Claude" }));
    expect(card.getByText("Agents (2)")).toBeTruthy();
    const first = await row("Opus");
    expect(first.getByText("opus")).toBeTruthy();
    expect(first.getByText("Fast")).toBeTruthy();
    expect(first.getByText("Default")).toBeTruthy();
    expect((await row("Sonnet")).getByText("sonnet")).toBeTruthy();
  });

  test("the default agent shows Set as default disabled, and another can be made it", async () => {
    const { writes } = serve();

    const button = async (name: string) =>
      (await row(name)).getByRole("button", { name: "Set as default" }) as HTMLButtonElement;
    expect((await button("Opus")).disabled).toBe(true);
    fireEvent.click(await button("Sonnet"));

    await waitFor(() => expect(writes("POST", "/aiagents/a-2/set-default")).toHaveLength(1));
  });

  test("an agent is saved with only a name", async () => {
    const { writes } = serve();
    await openNewAgent();

    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "Plain" } });
    fireEvent.click(screen.getByRole("button", { name: "Create" }));

    await waitFor(() => expect(screen.queryByRole("heading", { name: "New Agent" })).toBeNull());
    expect(writes("POST", "/aiagents")[0].body).toEqual({
      aiProviderId: "ai-1",
      name: "Plain",
      tags: [],
      parallelism: 0,
      model: "",
      customMcpServersJson: "",
      opencodeConfigJson: "",
      extraArgs: "",
    });
  });

  test("a setting takes an own value and goes back to the provider's", async () => {
    const { writes } = serve();
    await editAgent("Sonnet");
    const model = () => screen.getByRole("textbox", { name: "Model" }) as HTMLInputElement;

    expect(setting("Model").getByText("Own value")).toBeTruthy();
    expect(model().value).toBe("sonnet");

    fireEvent.click(setting("Model").getByRole("button", { name: "Use provider's" }));
    expect(setting("Model").getByText("Provider's value")).toBeTruthy();
    expect(model().readOnly).toBe(true);
    await waitFor(() => expect(model().value).toBe("opus"));

    fireEvent.click(setting("Parallel limit").getByRole("button", { name: "Set own value" }));
    fireEvent.change(screen.getByRole("spinbutton", { name: "Parallel limit" }), {
      target: { value: "2" },
    });
    fireEvent.click(screen.getByRole("button", { name: "Update" }));

    await waitFor(() => expect(writes("PUT", "/aiagents/a-2")).toHaveLength(1));
    expect(writes("PUT", "/aiagents/a-2")[0].body).toMatchObject({ model: "", parallelism: 2 });
  });

  test("shows what the server says the agent gets", async () => {
    serve();
    await openNewAgent();
    const servers = setting("Custom MCP servers (JSON)");
    const result = () => screen.getByTestId("result-customMcpServersJson").textContent;

    const own = () =>
      screen.getByRole("textbox", { name: "Custom MCP servers (JSON)" }) as HTMLTextAreaElement;
    expect(own().readOnly).toBe(true);
    expect(own().value).toBe(provider.customMcpServersJson);
    await waitFor(() => expect(result()).toContain('"docs"'));

    fireEvent.click(servers.getByRole("button", { name: "Set own value" }));
    expect(own().value).toBe("");
    fireEvent.change(own(), { target: { value: '{"web":{"command":"web"}}' } });

    await waitFor(() => expect(result()).toContain('"web"'));
    expect(result()).toContain('"docs"');
    expect(servers.getByText(/replaces only what it names; null removes/)).toBeTruthy();
  });

  test("a refused save shows its error at the setting it is about", async () => {
    serve(refusing({ error: "Extra CLI arguments: --model is not allowed.", field: "extraArgs" }));
    await openNewAgent();

    fireEvent.click(setting("Extra CLI arguments").getByRole("button", { name: "Set own value" }));
    fireEvent.change(screen.getByRole("textbox", { name: "Extra CLI arguments" }), {
      target: { value: "--model x" },
    });
    fireEvent.click(screen.getByRole("button", { name: "Create" }));

    const alert = await setting("Extra CLI arguments").findByRole("alert");
    expect(alert.textContent).toBe("Extra CLI arguments: --model is not allowed.");
    expect(screen.getAllByRole("alert")).toHaveLength(1);
    expect(screen.getByRole("heading", { name: "New Agent" })).toBeTruthy();
  });

  const previewOf = (extraArgs: string | null, problems: object[] = []) =>
    reply(200, {
      model: "opus",
      customMcpServersJson: null,
      extraArgs,
      opencodeConfigJson: null,
      problems,
    });

  const typeArguments = (value: string) =>
    fireEvent.change(screen.getByRole("textbox", { name: "Extra CLI arguments" }), {
      target: { value },
    });

  test("shows a preview's problem at its setting, and drops it when the next preview fails", async () => {
    serve(({ path, body }) => {
      if (!path.toLowerCase().endsWith("/preview")) return undefined;
      const own = (body as Record<string, string>).extraArgs;
      if (own === "--effort low") return reply(500, {});
      return previewOf(
        own,
        own ? [{ field: "extraArgs", message: "--model is not allowed." }] : [],
      );
    });
    await openNewAgent();
    const args = setting("Extra CLI arguments");
    fireEvent.click(args.getByRole("button", { name: "Set own value" }));

    typeArguments("--model x");
    expect((await args.findByRole("alert")).textContent).toBe("--model is not allowed.");
    expect(screen.getByTestId("result-extraArgs").textContent).toBe("—");

    typeArguments("--effort low");
    await waitFor(() =>
      expect(screen.getByTestId("result-extraArgs").textContent).toBe(
        "Could not work out the result.",
      ),
    );
    expect(args.queryByRole("alert")).toBeNull();
  });

  test("says so when the type's settings cannot be loaded", async () => {
    serve(({ path }) =>
      path.toLowerCase().endsWith("/config-schema") ? reply(500, {}) : undefined,
    );
    fireEvent.click(await screen.findByRole("button", { name: "+ Add agent" }));

    expect((await screen.findByRole("alert")).textContent).toMatch(
      /Could not load the other settings/,
    );
    expect(screen.queryByRole("group", { name: "Extra CLI arguments" })).toBeNull();
  });

  test("sends back a stored setting the form does not offer", async () => {
    const stored = { ...sonnet, opencodeConfigJson: '{"theme":"dark"}' };
    const { writes } = serve(({ method, path }) =>
      method === "GET" && path.toLowerCase().endsWith("/aiagents")
        ? reply(200, [opus, stored])
        : undefined,
    );
    await editAgent("Sonnet");

    expect(screen.queryByRole("group", { name: /OpenCode/ })).toBeNull();
    fireEvent.click(screen.getByRole("button", { name: "Update" }));

    await waitFor(() => expect(writes("PUT", "/aiagents/a-2")).toHaveLength(1));
    expect(writes("PUT", "/aiagents/a-2")[0].body).toMatchObject({
      opencodeConfigJson: '{"theme":"dark"}',
    });
    expect(writes("PUT", "/aiagents/a-2")[0].body).not.toHaveProperty("isDefault");
  });

  test("shows the framework's own validation at the field it names", async () => {
    serve(refusing({ errors: { Name: ["The Name field is required."] } }));
    await openNewAgent();

    fireEvent.click(screen.getByRole("button", { name: "Create" }));

    const alert = await screen.findByRole("alert");
    expect(alert.textContent).toBe("The Name field is required.");
    expect(alert.parentElement?.contains(screen.getByLabelText("Name"))).toBe(true);
  });

  test.each([
    ["name", "Name"],
    // Drawn by the type's own config fields rather than by the form.
    ["extraArgs", "Extra CLI arguments"],
  ])("a refused provider save shows its error at %s", async (name, label) => {
    serve(refusing({ error: "Refused.", field: name }));
    const card = within(await screen.findByRole("region", { name: "Claude" }));
    fireEvent.click(card.getAllByRole("button", { name: "Edit" })[0]);
    await screen.findByLabelText("Extra CLI arguments");

    fireEvent.click(screen.getByRole("button", { name: "Update" }));

    const alert = await screen.findByRole("alert");
    expect(alert.textContent).toBe("Refused.");
    expect(alert.parentElement?.contains(screen.getByLabelText(label))).toBe(true);
    expect(screen.getByRole("heading", { name: "Edit Provider" })).toBeTruthy();
  });

  test("a refused Set as default shows why", async () => {
    serve(refusing({ error: "Another agent was made the default." }));

    fireEvent.click((await row("Sonnet")).getByRole("button", { name: "Set as default" }));

    expect((await screen.findByRole("alert")).textContent).toBe(
      "Another agent was made the default.",
    );
  });

  test("clearing the tags saves none, and an agent's own tag moves from nobody", async () => {
    const { writes } = serve();
    await editAgent("Opus");

    fireEvent.change(screen.getByLabelText(/^Tags/), { target: { value: "fast" } });
    expect(screen.queryByText(/Saving moves/)).toBeNull();
    fireEvent.change(screen.getByLabelText(/^Tags/), { target: { value: "" } });
    fireEvent.click(screen.getByRole("button", { name: "Update" }));

    await waitFor(() => expect(writes("PUT", "/aiagents/ai-1")).toHaveLength(1));
    expect(writes("PUT", "/aiagents/ai-1")[0].body).toMatchObject({ tags: [] });
  });

  test("saves the edited tags, and says whom a tag would move from", async () => {
    const { writes } = serve();
    await editAgent("Sonnet");

    fireEvent.change(screen.getByLabelText(/^Tags/), { target: { value: " QA , fast,, " } });
    expect(screen.getByText("Saving moves fast from Opus (Claude)")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Update" }));

    await waitFor(() => expect(writes("PUT", "/aiagents/a-2")).toHaveLength(1));
    expect(writes("PUT", "/aiagents/a-2")[0].body).toMatchObject({ tags: ["QA", "fast"] });
  });

  test("a new provider's first agent is named after it until the name is edited", async () => {
    const { writes } = serve();
    fireEvent.click(await screen.findByRole("button", { name: "+ New Provider" }));
    const agentName = () => screen.getByLabelText("First agent’s name") as HTMLInputElement;

    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "Max" } });
    expect(agentName().value).toBe("Max");
    fireEvent.change(agentName(), { target: { value: "Opus" } });
    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "Max plan" } });
    expect(agentName().value).toBe("Opus");
    fireEvent.change(screen.getByLabelText("Type"), { target: { value: "claude-code" } });
    fireEvent.click(screen.getByRole("button", { name: "Create" }));

    await waitFor(() => expect(writes("POST", "/aiproviders")).toHaveLength(1));
    expect(writes("POST", "/aiproviders")[0].body).toMatchObject({
      name: "Max plan",
      agentName: "Opus",
    });
  });
});
