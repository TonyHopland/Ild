import { fireEvent, screen, within } from "@testing-library/react";

/** Opens a loop row's ••• menu and chooses `item` from it: Archive, Unarchive, Clone or Versions. */
export function chooseFromLoopMenu(loopName: string, item: string, within_?: HTMLElement) {
  const scope = within_ ? within(within_) : screen;
  fireEvent.click(scope.getByRole("button", { name: `Actions for ${loopName}` }));
  fireEvent.click(screen.getByRole("menuitem", { name: item }));
}
