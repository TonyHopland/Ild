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

/** A request of chat-1 that follows the reply with sequence `after`. */
function chatRequest(after: number) {
  const request = makeRequest({ createdAt: "2026-01-01T10:02:00Z" });
  return {
    ...request,
    requester: { ...request.requester, kind: "chat", chatReplySequence: after },
  };
}

async function clickMark(page: Page, project: string) {
  const chats = page.getByRole("button", { name: "Chats", exact: true });
  if (project === "phone") await chats.click();
  await page.getByRole("button", { name: /^Needs you: show/ }).click();
}

function stream(server: FakeServer, delta: string) {
  server.push("chat", "ChatTurnProgress", { chatSessionId: "chat-1", turnId: "turn-1", delta });
}

for (const from of ["chat-1", "chat-2"]) {
  test(
    `the Needs you mark goes from ${from} to the pending request and stays there while a reply streams`,
    { tag: "@phone" },
    async ({ server, page }, testInfo) => {
      server.requests = [chatRequest(2)];
      server.chats = [
        { ...chatSession(), needsYou: true },
        { ...chatSession(), id: "chat-2", name: "Another chat", messages: [] },
      ];
      await page.goto(`/chat/${from}`);
      await expect.poll(() => server.invoked("SubscribeToChat")).toBe(true);
      const card = page.getByTestId("request-card");
      if (from === "chat-1") {
        await expect(card).toBeAttached();
        await expect.poll(() => fromBottom(page)).toBeLessThan(2);
        await expect(card).not.toBeInViewport();
      }

      await clickMark(page, testInfo.project.name);
      await expect(card).toHaveAttribute("data-revealed");
      await expectInside(card, transcript(page));
      const before = await scrollTop(page);

      server.push("chat", "ChatTurnStarted", { chatSessionId: "chat-1", turnId: "turn-1" });
      stream(server, LARGE);
      await expect(page.getByText("Paragraph 40 of the reply.")).toBeAttached();
      await expect(newMessages(page)).toBeVisible();
      expect(await scrollTop(page)).toBe(before);
      await expectInside(card, transcript(page));

      await newMessages(page).click();
      await expect.poll(() => fromBottom(page)).toBeLessThan(2);
    },
  );
}

test(
  "a request of the running turn stays in place while the reply above it grows",
  { tag: "@phone" },
  async ({ server, page }, testInfo) => {
    server.requests = [chatRequest(31)];
    server.chats = [{ ...chatSession(), needsYou: true, activeTurnId: "turn-1" }];
    await page.goto("/chat/chat-1");
    await expect.poll(() => server.invoked("SubscribeToChat")).toBe(true);
    const card = page.getByTestId("request-card");
    await expect(card).toBeInViewport();
    stream(server, LARGE);
    await expect.poll(() => fromBottom(page)).toBeLessThan(2);

    await clickMark(page, testInfo.project.name);
    await expect(card).toHaveAttribute("data-revealed");
    const top = async () => (await card.boundingBox())!.y;
    const before = await top();
    // The browser snaps a scroll position to whole pixels.
    const moved = async () => Math.abs((await top()) - before);

    for (const part of ["First", "Second"]) {
      stream(server, `\n\n${part} addition.\n\n${LARGE}`);
      await expect(page.getByText(`${part} addition.`)).toBeAttached();
      await expect.poll(moved).toBeLessThanOrEqual(1);
    }
    await expectInside(card, transcript(page));

    // Once the reader scrolls, the card goes where the content takes it.
    await transcript(page).hover();
    await page.mouse.wheel(0, -200);
    await expect.poll(top).toBeGreaterThan(before + 100);
    const scrolled = await scrollTop(page);
    stream(server, "\n\nThird addition.");
    await expect(page.getByText("Third addition.")).toBeAttached();
    expect(await scrollTop(page)).toBe(scrolled);

    await newMessages(page).click();
    await expect.poll(() => fromBottom(page)).toBeLessThan(2);
  },
);

test("hovering a row while selecting chats leaves its checkbox in place", async ({
  server,
  page,
}) => {
  server.chats = [
    { ...chatSession(), needsYou: true },
    { ...chatSession(), id: "chat-2" },
  ];
  await page.goto("/chat/chat-2");
  const list = page.getByRole("complementary", { name: "Chats" });
  await list.getByRole("button", { name: "Select" }).click();
  const boxes = list.getByRole("checkbox", { name: /^Select chat/ });
  const all = (await list.getByRole("checkbox", { name: "Select all" }).boundingBox())!;
  for (const box of [boxes.first(), boxes.last()]) {
    await box.hover();
    expect((await box.boundingBox())!.x).toBe(all.x);
  }
});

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
