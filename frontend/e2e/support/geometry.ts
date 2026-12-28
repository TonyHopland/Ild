import { expect, type Locator, type Page } from "playwright/test";

export async function box(locator: Locator) {
  await expect(locator).toBeVisible();
  return (await locator.boundingBox())!;
}

/** Each of `inner` lies wholly inside `outer`, to within a pixel. */
export async function expectInside(inner: Locator, outer: Locator): Promise<void> {
  await expect
    .poll(async () => {
      const frame = (await outer.boundingBox())!;
      const outside: string[] = [];
      for (const element of await inner.all()) {
        const b = await element.boundingBox();
        if (
          !b ||
          b.x < frame.x - 1 ||
          b.y < frame.y - 1 ||
          b.x + b.width > frame.x + frame.width + 1 ||
          b.y + b.height > frame.y + frame.height + 1
        )
          outside.push((await element.textContent())?.trim() ?? "");
      }
      return outside;
    })
    .toEqual([]);
}

/**
 * Each of `elements` lies within the screen's width, and, unless it sits in a part that the reader
 * scrolls (`scrolled`), within its height.
 */
export async function expectOnScreen(
  page: Page,
  elements: Locator,
  { scrolled = false } = {},
): Promise<void> {
  const screen = page.viewportSize()!;
  await expect(elements.first()).toBeVisible();
  // Not scrolled into view first: that would pull a button in from the side.
  for (const element of await elements.all()) {
    const b = await box(element);
    const name = (await element.textContent()) ?? "";
    expect(b.x, name).toBeGreaterThanOrEqual(0);
    expect(b.x + b.width, name).toBeLessThanOrEqual(screen.width + 1);
    if (scrolled) continue;
    expect(b.y, name).toBeGreaterThanOrEqual(0);
    expect(b.y + b.height, name).toBeLessThanOrEqual(screen.height + 1);
  }
}

/** Neither the page nor any vertically scrolling part of `root` scrolls sideways. */
export async function expectNoSidewaysScroll(page: Page, root: Locator): Promise<void> {
  const frame = await box(root);
  expect(frame.x).toBeGreaterThanOrEqual(0);
  expect(frame.x + frame.width).toBeLessThanOrEqual(page.viewportSize()!.width + 1);
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(
    page.viewportSize()!.width,
  );
  const wide = await root.evaluate((element) =>
    [element, ...element.querySelectorAll("*")]
      .filter((e) => {
        const style = getComputedStyle(e);
        // A strip that only scrolls sideways, such as the tab bar or a code block, is meant to.
        return (
          (style.overflowY === "auto" || style.overflowY === "scroll" || e === element) &&
          !e.matches("[role=tablist], pre, table") &&
          e.scrollWidth > e.clientWidth + 1
        );
      })
      .map((e) => `${e.tagName}.${e.className}: ${e.scrollWidth} > ${e.clientWidth}`),
  );
  expect(wide).toEqual([]);
}

/**
 * Every enabled button in `root` has text, or an icon drawn in its text colour, that stands out
 * from what is behind it: at least 3:1 for each element that holds some of it.
 */
export async function expectReadableButtons(root: Locator): Promise<void> {
  await expect(root.locator("button:visible").first()).toBeVisible();
  const faint = await root.evaluate((element) => {
    const context = document.createElement("canvas").getContext("2d", {
      willReadFrequently: true,
    })!;
    // Painting lets the browser resolve every colour syntax and do the compositing.
    const painted = (layers: [color: string, opacity: number][]) => {
      for (const [color, opacity] of [["white", 1] as const, ...layers]) {
        context.globalAlpha = opacity;
        context.fillStyle = color;
        context.fillRect(0, 0, 1, 1);
      }
      return context.getImageData(0, 0, 1, 1).data;
    };
    const luminance = ([r, g, b]: Uint8ClampedArray) => {
      const linear = (c: number) =>
        c <= 10 ? c / 3294.6 : Math.pow((c / 255 + 0.055) / 1.055, 2.4);
      return 0.2126 * linear(r) + 0.7152 * linear(g) + 0.0722 * linear(b);
    };
    const contrast = (holder: Element) => {
      const chain: CSSStyleDeclaration[] = [];
      for (let e: Element | null = holder; e; e = e.parentElement)
        chain.unshift(getComputedStyle(e));
      let opacity = 1;
      const behind = chain.map((style): [string, number] => {
        opacity *= Number(style.opacity);
        return [style.backgroundColor, opacity];
      });
      const background = luminance(painted(behind));
      const text = luminance(painted([...behind, [chain[chain.length - 1].color, opacity]]));
      return (Math.max(text, background) + 0.05) / (Math.min(text, background) + 0.05);
    };
    // Text kept for screen readers alone is a pixel wide, and is not looked at.
    const holdsText = (e: Element) =>
      [...e.childNodes].some((n) => n.nodeType === Node.TEXT_NODE && n.textContent!.trim()) &&
      e.checkVisibility() &&
      e.getBoundingClientRect().width > 1;
    return [...element.querySelectorAll("button")]
      .filter((button) => !button.disabled && button.checkVisibility())
      .flatMap((button) => {
        const holders = [button, ...button.querySelectorAll("*")].filter(holdsText);
        if (holders.length === 0) holders.push(button.querySelector("svg") ?? button);
        return holders.flatMap((holder) => {
          const ratio = contrast(holder);
          const name = holder.textContent!.trim() || button.getAttribute("aria-label");
          return ratio < 3 ? [`${name} (${ratio.toFixed(2)}:1)`] : [];
        });
      });
  });
  expect(faint).toEqual([]);
}

/** Each of `elements` is what a tap on its middle reaches: nothing clips or covers it. */
export async function expectUncovered(elements: Locator): Promise<void> {
  await expect(elements.first()).toBeVisible();
  for (const element of await elements.all()) {
    const reached = await element.evaluate((e) => {
      const { x, y, width, height } = e.getBoundingClientRect();
      return e.contains(document.elementFromPoint(x + width / 2, y + height / 2));
    });
    expect(reached, (await element.textContent()) ?? "").toBe(true);
  }
}

/** The chat button covers none of `controls`, once each is scrolled into view. */
export async function expectClearOfChat(page: Page, controls: Locator) {
  const chat = await box(page.getByRole("button", { name: "Open chat" }));
  await expect(controls.first()).toBeVisible();
  for (const control of await controls.all()) {
    await control.scrollIntoViewIfNeeded();
    const b = await box(control);
    const apart =
      b.x + b.width <= chat.x ||
      chat.x + chat.width <= b.x ||
      b.y + b.height <= chat.y ||
      chat.y + chat.height <= b.y;
    expect(apart, `${await control.textContent()} is under the chat button`).toBe(true);
  }
}

/** On a phone each of `controls` is tall enough for a finger. */
export async function expectTouchable(page: Page, controls: Locator): Promise<void> {
  if (page.viewportSize()!.width > 390) return;
  await expect(controls.first()).toBeVisible();
  for (const control of await controls.all())
    expect((await box(control)).height, (await control.textContent()) ?? "").toBeGreaterThanOrEqual(
      44,
    );
}
