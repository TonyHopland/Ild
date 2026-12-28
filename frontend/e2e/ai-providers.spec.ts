import { chatSession } from "./support/data";
import { expect, test } from "./support/app";
import { box, expectNoSidewaysScroll, expectOnScreen, expectUncovered } from "./support/geometry";

test.describe("AI providers and their agents", () => {
  test("a second agent with another model is chosen for a new chat", async ({ server, page }) => {
    server.providers = [];
    server.agents = [];
    await page.goto("/settings/ai-providers");

    await page.getByRole("button", { name: "+ New Provider" }).click();
    await page.getByLabel("Name", { exact: true }).fill("Claude");
    await page.getByLabel("Type").selectOption("claude-code");
    await page.getByLabel("Base URL").fill("https://ai.example.com");
    await page.getByLabel("Settings (JSON)").fill('{"model":"opus"}');
    await page.getByLabel("First agent’s name").fill("Opus");
    await page.getByRole("button", { name: "Create" }).click();

    const card = page.getByRole("region", { name: "Claude" });
    await expect(card.getByRole("group", { name: "Opus" })).toContainText("opus");

    await card.getByRole("button", { name: "+ Add agent" }).click();
    await page.getByLabel("Name", { exact: true }).fill("Sonnet");
    await page
      .getByRole("group", { name: "Settings (JSON)" })
      .getByRole("button", { name: "Set own value" })
      .click();
    await page.getByRole("textbox", { name: "Settings (JSON)" }).fill('{"model":"sonnet"}');
    await page.getByRole("button", { name: "Create" }).click();
    await expect(card.getByRole("group", { name: "Sonnet" })).toContainText("sonnet");

    const sonnet = server.agents.find((a) => a.name === "Sonnet")!;
    const chat = { ...chatSession(), aiProviderId: sonnet.id, messages: [] };
    server.answerNewChat(chat);
    await page.goto("/chat");
    await page
      .getByRole("combobox", { name: "AI agent" })
      .selectOption({ label: "Sonnet (Claude)" });
    await page.getByRole("textbox", { name: "Chat message" }).fill("Hello");
    await page.getByRole("button", { name: "Send" }).click();

    await expect
      .poll(() => server.writes.find((w) => w.call === "POST /chat")?.body.aiProviderId)
      .toBe(sonnet.id);
    await expect
      .poll(() => server.writes.some((w) => w.call === `POST /chat/${chat.id}/messages`))
      .toBe(true);
  });

  test(
    "the page and the agent form fit the screen, and switching a value moves no button",
    { tag: "@phone" },
    async ({ server, page }) => {
      server.agents.push({
        ...server.agents[0],
        id: "agent-2",
        name: "A second agent with a rather long name",
        isDefault: false,
        tags: ["Fast", "Thinking", "Review"],
        effectiveModel: "a-provider-with-a-long-model-identifier-2026-01-01",
      });
      await page.goto("/settings/ai-providers");

      const card = page.getByRole("region", { name: server.providers[0].name });
      await expectOnScreen(page, card.getByRole("button"), { scrolled: true });
      await expectNoSidewaysScroll(page, page.locator(".settings-pane"));

      for (const owner of [
        `provider ${server.providers[0].name}`,
        "agent A second agent with a rather long name",
      ]) {
        const more = card.getByRole("button", { name: `More actions for ${owner}` });
        await more.click();
        const menu = page.getByRole("menu");
        const items = menu.getByRole("menuitem");
        await expectOnScreen(page, menu);
        await expectUncovered(items);
        await expectNoSidewaysScroll(page, page.locator(".settings-pane"));
        await page.keyboard.press("Escape");
        await expect(menu).toBeHidden();
      }

      await card.getByRole("button", { name: "+ Add agent" }).click();
      const settings = page.getByRole("group", { name: "Settings (JSON)" });
      const toggle = settings.getByRole("button");
      const args = page.getByRole("group", { name: "Extra CLI arguments" }).getByRole("button");
      await expect(settings.getByTestId("result-settings")).toHaveText("Nothing");
      const before = [await box(toggle), await box(args)];
      await toggle.click();
      await expect(toggle).toHaveText("Use provider's");
      expect([await box(toggle), await box(args)]).toEqual(before);
      await expectOnScreen(page, toggle, { scrolled: true });
      await expectNoSidewaysScroll(page, page.locator(".modal-content"));
    },
  );

  test("an open menu low on a narrow desktop lies over the chat button", async ({
    server,
    page,
  }) => {
    server.agents.push(
      ...[2, 3, 4, 5, 6].map((n) => ({
        ...server.agents[0],
        id: `agent-${n}`,
        name: `Agent ${n}`,
        isDefault: false,
      })),
    );
    await page.setViewportSize({ width: 1024, height: 700 });
    await page.goto("/settings/ai-providers");

    const more = page.getByRole("button", { name: "More actions for agent Agent 3" });
    await more.evaluate((button) => {
      const main = button.closest(".app-main")!;
      main.scrollTop +=
        button.getBoundingClientRect().bottom - (main.getBoundingClientRect().bottom - 170);
    });
    await more.click();

    const remove = page.getByRole("menuitem", { name: "Delete" });
    const chat = await box(page.getByRole("button", { name: "Open chat" }));
    const item = await box(remove);
    const overlap = {
      left: Math.max(item.x, chat.x),
      right: Math.min(item.x + item.width, chat.x + chat.width),
      top: Math.max(item.y, chat.y),
      bottom: Math.min(item.y + item.height, chat.y + chat.height),
    };
    expect(overlap.right).toBeGreaterThan(overlap.left);
    expect(overlap.bottom).toBeGreaterThan(overlap.top);
    const onTop = await remove.evaluate(
      (element, { left, right, top, bottom }) =>
        element.contains(document.elementFromPoint((left + right) / 2, (top + bottom) / 2)),
      overlap,
    );
    expect(onTop).toBe(true);
  });

  test("the result box follows its content up to its limit", async ({ page }) => {
    await page.goto("/settings/ai-providers");
    await page.getByRole("button", { name: "+ Add agent" }).click();

    for (const [name, label, field, limit, long] of [
      [
        "Settings (JSON)",
        "Settings (JSON)",
        "settings",
        336,
        JSON.stringify({ docs: { command: "docs", args: Array(30).fill("--flag") } }),
      ],
      [
        "Extra CLI arguments",
        "Extra CLI arguments",
        "extraArgs",
        88,
        Array(30).fill("--flag").join("\n"),
      ],
    ] as const) {
      const setting = page.getByRole("group", { name });
      const result = setting.getByTestId(`result-${field}`);
      const height = async () => (await box(result)).height;

      await expect(result).toHaveText("Nothing");
      expect(await height()).toBeLessThan(40);

      await setting.getByRole("button", { name: "Set own value" }).click();
      await setting.getByRole("textbox", { name: label }).fill(long);
      await expect.poll(height).toBe(limit);
      expect(await result.evaluate((el) => el.scrollHeight > el.clientHeight)).toBe(true);
    }
  });
});
