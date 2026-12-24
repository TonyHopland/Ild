import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { render, screen, cleanup, within, fireEvent } from "@testing-library/react";
import { MemoryRouter, Route, Routes } from "react-router";
import { AuthContext } from "../hooks/useAuth";
import Header from "./Header";
import { RouteBoundary } from "./ErrorBoundary";
import { NeedsYouProviders } from "../test-support.needsYou";

afterEach(cleanup);

function Crash(): never {
  throw new Error("page blew up");
}

function renderShell() {
  vi.spyOn(console, "error").mockImplementation(() => {});
  render(
    <MemoryRouter initialEntries={["/chat"]}>
      <AuthContext.Provider
        value={{
          user: { id: "1", username: "test", createdAt: "" },
          token: "t",
          isAuthenticated: true,
          isLoading: false,
          login: vi.fn(),
          logout: vi.fn(),
        }}
      >
        <Header />
        <Routes>
          <Route
            path="/chat"
            element={
              <RouteBoundary>
                <Crash />
              </RouteBoundary>
            }
          />
          <Route
            path="/taskboard"
            element={
              <RouteBoundary>
                <p>The board</p>
              </RouteBoundary>
            }
          />
        </Routes>
      </AuthContext.Provider>
    </MemoryRouter>,
    { wrapper: NeedsYouProviders },
  );
}

describe("a page that crashes", () => {
  test("leaves the header in place, shows the error inline, and clears when navigating away", () => {
    renderShell();

    expect(screen.getByRole("alert").textContent).toContain("page blew up");
    expect(screen.getByRole("button", { name: "Try again" })).toBeTruthy();
    const nav = within(screen.getByRole("navigation"));
    expect(nav.getAllByRole("link")).toHaveLength(6);

    fireEvent.click(nav.getByRole("link", { name: "Taskboard" }));
    expect(screen.queryByRole("alert")).toBeNull();
    expect(screen.getByText("The board")).toBeTruthy();
  });
});
