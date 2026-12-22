import type { Page } from "playwright/test";
import { makeRequest } from "../src/test-support.requests";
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

test(
  "the Needs you mark goes to the pending request and stays there while a reply streams",
  { tag: "@phone" },
  async ({ server, page }, testInfo) => {
    const request = makeRequest({ createdAt: "2026-01-01T10:02:00Z" });
    server.requests = [
      { ...request, requester: { ...request.requester, kind: "chat", chatReplySequence: 2 } },
    ];
    server.chats = [{ ...chatSession(), needsYou: true }];
    await page.goto("/chat/chat-1");
    await expect.poll(() => server.invoked("SubscribeToChat")).toBe(true);
    const card = page.getByTestId("request-card");
    await expect(card).toBeAttached();
    await expect.poll(() => fromBottom(page)).toBeLessThan(2);
    await expect(card).not.toBeInViewport();

    if (testInfo.project.name === "phone")
      await page.getByRole("button", { name: "Chats" }).click();
    await page.getByRole("button", { name: /^Needs you: show/ }).click();
    await expect(card).toHaveAttribute("data-revealed");
    await expectInside(card, transcript(page));
    const before = await scrollTop(page);

    server.push("chat", "ChatTurnStarted", { chatSessionId: "chat-1", turnId: "turn-1" });
    server.push("chat", "ChatTurnProgress", {
      chatSessionId: "chat-1",
      turnId: "turn-1",
      delta: LARGE,
    });
    await expect(page.getByText("Paragraph 40 of the reply.")).toBeAttached();
    await expect(newMessages(page)).toBeVisible();
    expect(await scrollTop(page)).toBe(before);
    await expectInside(card, transcript(page));

    await newMessages(page).click();
    await expect.poll(() => fromBottom(page)).toBeLessThan(2);
  },
);

test("the Needs you mark is a full-height button that no row grows or moves for", async ({
  server,
  page,
}) => {
  server.chats = [
    { ...chatSession(), id: "chat-1", name: "Waiting chat", needsYou: true },
    { ...chatSession(), id: "chat-2", name: "Plain chat" },
  ];
  await page.goto("/chat/chat-2");
  const list = page.getByRole("complementary", { name: "Chats" });
  const row = (name: string) => list.getByRole("listitem").filter({ hasText: name });
  const mark = row("Waiting chat").getByRole("button", { name: /^Needs you:/ });
  const menu = row("Waiting chat").getByRole("button", { name: /^Actions for chat/ });

  const height = async (name: string) => (await row(name).boundingBox())!.height;
  expect(await height("Waiting chat")).toBe(await height("Plain chat"));
  expect((await mark.boundingBox())!.height).toBe(await height("Waiting chat"));
  const before = (await mark.boundingBox())!;
  await row("Waiting chat").hover();
  await expect(menu).toHaveCSS("opacity", "1");
  expect(await mark.boundingBox()).toEqual(before);
  expect((await menu.boundingBox())!.x).toBeGreaterThanOrEqual(before.x + before.width);
});

test("working, unread and needs you are three different marks in the chat list", async ({
  server,
  page,
}) => {
  server.chats = [
    { ...chatSession(), id: "chat-1", name: "Working chat", isBusy: true },
    { ...chatSession(), id: "chat-2", name: "Unread chat", hasUnread: true },
    { ...chatSession(), id: "chat-3", name: "Waiting chat", needsYou: true },
    { ...chatSession(), id: "chat-4", name: "Open chat" },
  ];
  await page.goto("/chat/chat-4");
  const list = page.getByRole("complementary", { name: "Chats" });
  const row = (name: string) => list.getByRole("listitem").filter({ hasText: name });
  const working = row("Working chat").getByRole("img", { name: "Working…" });
  const unread = row("Unread chat").getByRole("img", { name: "Unread reply" });
  const needsYou = row("Waiting chat").getByRole("button", { name: /^Needs you:/ });

  await expect(working).toHaveCSS("background-color", "rgb(112, 112, 144)");
  await expect(working).toHaveCSS("animation-name", "chat-working-pulse");
  await expect(unread).toHaveCSS("background-color", "rgb(239, 68, 68)");
  await expect(unread).toHaveCSS("animation-name", "none");
  await expect(needsYou).toHaveText("!");
  await expect(needsYou.locator("span")).toHaveCSS("color", "rgb(245, 158, 11)");
  for (const mark of [working, unread, needsYou]) await expectInside(mark, list);
});
