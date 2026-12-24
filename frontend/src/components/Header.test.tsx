import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { render, screen, cleanup, within, fireEvent } from "@testing-library/react";
import { MemoryRouter, useLocation } from "react-router";
import { AuthContext } from "../hooks/useAuth";
import Header from "./Header";
import { NeedsYouProviders } from "../test-support.needsYou";

afterEach(cleanup);

function Where() {
  return <div data-testid="where">{useLocation().pathname}</div>;
}

function renderHeader(path = "/taskboard") {
  const logout = vi.fn();
  const authValue = {
    user: { id: "1", username: "test", createdAt: "" },
    token: "test-token",
    isAuthenticated: true,
    isLoading: false,
    login: vi.fn(),
    logout,
  };

  render(
    <MemoryRouter initialEntries={[path]}>
      <AuthContext.Provider value={authValue}>
        <Header />
        <Where />
      </AuthContext.Provider>
    </MemoryRouter>,
    { wrapper: NeedsYouProviders },
  );
  return logout;
}

describe("Header nav items", () => {
  test("has no WorkItem Server, Loop Runs or Remote Providers link and keeps every other item in order", () => {
    renderHeader();

    const nav = within(screen.getByRole("navigation"));
    expect(nav.getAllByRole("link").map((l) => l.textContent)).toEqual([
      "Taskboard",
      "Needs you",
      "Chat",
      "Loop Editor",
      "Analytics",
      "Settings",
    ]);
  });
});

describe("Header Settings tab and user menu", () => {
  test.each(["/settings", "/settings/repositories", "/settings/ai-providers", "/settings/user"])(
    "the Settings tab, not the user button, is marked as open on %s",
    (path) => {
      renderHeader(path);
      expect(screen.getByRole("link", { name: "Settings" }).className).toContain("active");
      expect(screen.getByRole("button", { name: "test" }).className).not.toContain("active");
    },
  );

  test("the Settings tab is not marked on another page", () => {
    renderHeader("/chat");
    expect(screen.getByRole("link", { name: "Settings" }).className).not.toContain("active");
  });

  test("the username opens User settings and Log out", () => {
    const logout = renderHeader();

    fireEvent.click(screen.getByRole("button", { name: "test" }));
    const menu = within(screen.getByRole("menu", { name: "User" }));
    expect(menu.getAllByRole("menuitem").map((i) => i.textContent)).toEqual([
      "User settings",
      "Log out",
    ]);

    fireEvent.click(menu.getByRole("menuitem", { name: "Log out" }));
    expect(logout).toHaveBeenCalled();
  });

  test("User settings opens the user's section of Settings", () => {
    renderHeader();

    fireEvent.click(screen.getByRole("button", { name: "test" }));
    fireEvent.click(screen.getByRole("menuitem", { name: "User settings" }));
    expect(screen.getByTestId("where").textContent).toBe("/settings/user");
  });
});

describe("Header brand", () => {
  test("shows the logo inside the brand link, which keeps the name ILD", () => {
    renderHeader();

    const brand = screen.getByRole("link", { name: "ILD" });
    const logo = brand.querySelector("img");
    expect(logo?.getAttribute("src")).toBe("/ild.svg");
    expect(logo?.getAttribute("alt")).toBe("");
  });
});
