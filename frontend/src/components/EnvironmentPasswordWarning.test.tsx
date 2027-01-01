import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { MemoryRouter } from "react-router";
import { EnvironmentPasswordBanner } from "./EnvironmentPasswordWarning";
import * as useAuthHook from "../hooks/useAuth";
import { authService } from "../services/auth";

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  localStorage.clear();
  sessionStorage.clear();
});

const user = { id: "u", username: "u", createdAt: "", usesEnvironmentPassword: true };

function renderBanner() {
  vi.spyOn(useAuthHook, "useAuth").mockReturnValue({ user } as any);
  return render(
    <MemoryRouter>
      <EnvironmentPasswordBanner />
    </MemoryRouter>,
  );
}

describe("EnvironmentPasswordBanner", () => {
  test("links to the user settings and stays dismissed until the next sign-in", () => {
    const first = renderBanner();
    expect(screen.getByRole("link", { name: "Change password" }).getAttribute("href")).toBe(
      "/settings/user",
    );

    fireEvent.click(screen.getByRole("button", { name: "Dismiss" }));
    expect(screen.queryByRole("status")).toBeNull();

    // A reload.
    first.unmount();
    const second = renderBanner();
    expect(screen.queryByRole("status")).toBeNull();

    second.unmount();
    authService.setAuth(user, "another-token");
    renderBanner();
    expect(screen.getByRole("status")).toBeTruthy();
  });
});
