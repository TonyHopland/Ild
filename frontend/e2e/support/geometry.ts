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

export async function expectOnScreen(page: Page, elements: Locator): Promise<void> {
  const screen = page.viewportSize()!;
  await expect(elements.first()).toBeVisible();
  // Not scrolled into view first: that would pull a button in from the side.
  for (const element of await elements.all()) {
    const b = await box(element);
    const name = (await element.textContent()) ?? "";
    expect(b.x, name).toBeGreaterThanOrEqual(0);
    expect(b.x + b.width, name).toBeLessThanOrEqual(screen.width + 1);
  }
}

/** Neither the page nor any vertically scrolling part of `root` scrolls sideways. */
export async function expectNoSidewaysScroll(page: Page, root: Locator): Promise<void> {
  await expect(root).toBeVisible();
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
 * from what is behind it: at least 3:1 against its composited backgrounds.
 */
export async function expectReadableButtons(root: Locator): Promise<void> {
  await expect(root.locator("button:visible").first()).toBeVisible();
  const faint = await root.evaluate((element) => {
    const context = document.createElement("canvas").getContext("2d", {
      willReadFrequently: true,
    })!;
    // Painting lets the browser resolve every colour syntax and do the compositing.
    const painted = (colors: string[]) => {
      for (const color of colors) {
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
    return [...element.querySelectorAll("button")]
      .filter((button) => !button.disabled && button.checkVisibility())
      .flatMap((button) => {
        const behind: string[] = [];
        for (let e: Element | null = button; e; e = e.parentElement)
          behind.unshift(getComputedStyle(e).backgroundColor);
        const background = luminance(painted(["white", ...behind]));
        const text = luminance(painted(["white", ...behind, getComputedStyle(button).color]));
        const ratio = (Math.max(text, background) + 0.05) / (Math.min(text, background) + 0.05);
        const name = button.textContent!.trim() || button.getAttribute("aria-label");
        return ratio < 3 ? [`${name} (${ratio.toFixed(2)}:1)`] : [];
      });
  });
  expect(faint).toEqual([]);
}
