import type { Page } from "playwright/test";
import { chatMessage, chatSession } from "./support/data";
import { expect, test, type FakeServer } from "./support/app";
import { expectInside } from "./support/geometry";

const transcript = (page: Page) => page.locator(".chat-panel-body");
const newMessages = (page: Page) => page.getByRole("button", { name: "↓ New messages" });
const fromBottom = (page: Page) =>
  transcript(page).evaluate((e) => Math.round(e.scrollHeight - e.scrollTop - e.clientHeight));
const scrollTop = (page: Page) => transcript(page).evaluate((e) => e.scrollTop);

const LARGE = Array.from({ length: 40 }, (_, i) => `Paragraph ${i + 1} of the reply.`).join("\n\n");

function receive(server: FakeServer) {
  server.push("chat", "ChatMessageAppended", {
    chatSessionId: "chat-1",
    turnId: "turn-1",
    message: chatMessage(32, LARGE),
  });
}

/** Scrolls as a person does, and waits for the view to have heard it. */
async function scrollUp(page: Page) {
  await transcript(page).hover();
  await page.mouse.wheel(0, -600);
  await expect.poll(() => fromBottom(page)).toBeGreaterThan(300);
}

test.describe("chat", () => {
  test.beforeEach(async ({ server, page }) => {
    server.chats = [chatSession()];
    await page.goto("/chat/chat-1");
    await expect.poll(() => server.invoked("SubscribeToChat")).toBe(true);
    await expect(page.getByText("Message 30 about the release.")).toBeInViewport();
    await expect.poll(() => fromBottom(page)).toBeLessThan(2);
  });

  test(
    "a large message keeps a view at the bottom there",
    { tag: "@phone" },
    async ({ server, page }) => {
      receive(server);
      await expect(page.getByText("Paragraph 40 of the reply.")).toBeInViewport();
      await expect.poll(() => fromBottom(page)).toBeLessThan(2);
      await expect(newMessages(page)).toBeHidden();
    },
  );

  test(
    "new content leaves a scrolled up view in place",
    { tag: "@phone" },
    async ({ server, page }) => {
      await scrollUp(page);
      const before = await scrollTop(page);
      receive(server);
      await expect(newMessages(page)).toBeVisible();
      await expect(page.getByText("Paragraph 40 of the reply.")).toBeAttached();
      expect(await scrollTop(page)).toBe(before);
      await expectInside(newMessages(page), transcript(page));
    },
  );

  test("the New messages button jumps back down", { tag: "@phone" }, async ({ server, page }) => {
    await scrollUp(page);
    receive(server);
    await newMessages(page).click();
    await expect.poll(() => fromBottom(page)).toBeLessThan(2);
    await expect(newMessages(page)).toBeHidden();
  });
});
