import { afterEach, expect, test, vi } from "vite-plus/test";
import { cleanup, fireEvent, render } from "@testing-library/react";
import { useLayoutEffect, useRef, type ReactNode } from "react";
import { useNumberShortcuts } from "./useNumberShortcuts";

afterEach(cleanup);

function Answers({ press }: { press: (index: number) => void }) {
  const controls = useRef<HTMLDivElement>(null);
  useNumberShortcuts(true, controls, press);
  return <div ref={controls} />;
}

/** Presses the key in the commit that draws its children, before any passive effect has run. */
function PressAsDrawn({ children }: { children: ReactNode }) {
  useLayoutEffect(() => {
    fireEvent.keyDown(window, { key: "1" });
  }, []);
  return children;
}

test("a key pressed as soon as the answers are drawn presses one", () => {
  const press = vi.fn();
  render(
    <PressAsDrawn>
      <Answers press={press} />
    </PressAsDrawn>,
  );
  expect(press).toHaveBeenCalledExactlyOnceWith(0);
});
