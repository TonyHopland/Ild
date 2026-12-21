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
    ]);
  });
});

describe("Header Admin menu", () => {
  test.each(["/settings/ild", "/settings/repositories", "/settings/ai-providers"])(
    "the Admin button is marked as the open tab on %s",
    (path) => {
      renderHeader(path);
      expect(screen.getByRole("button", { name: "Admin" }).className).toContain("active");
    },
  );

  test("the Admin button is not marked on an everyday page", () => {
    renderHeader("/chat");
    expect(screen.getByRole("button", { name: "Admin" }).className).not.toContain("active");
  });

  test("opens with who is signed in, the admin pages and Log out", () => {
    const logout = renderHeader();

    fireEvent.click(screen.getByRole("button", { name: "Admin" }));
    const menu = within(screen.getByRole("menu", { name: "Admin" }));
    expect(menu.getByText("Signed in as test")).toBeTruthy();
    expect(menu.getAllByRole("menuitem").map((i) => i.textContent)).toEqual([
      "Settings",
      "Repositories",
      "AI Providers",
      "Log out",
    ]);

    fireEvent.click(menu.getByRole("menuitem", { name: "Log out" }));
    expect(logout).toHaveBeenCalled();
  });

  test("an admin page is reached through the menu", () => {
    renderHeader();

    fireEvent.click(screen.getByRole("button", { name: "Admin" }));
    fireEvent.click(screen.getByRole("menuitem", { name: "Repositories" }));
    expect(screen.getByTestId("where").textContent).toBe("/settings/repositories");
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
