import { afterEach, beforeEach, describe, expect, test, vi } from "vite-plus/test";
import { render, screen, cleanup, fireEvent, waitFor, act } from "@testing-library/react";
import UserSettings from "./UserSettings";
import * as useAuthHook from "../../../hooks/useAuth";
import * as authServices from "../../../services/auth";
import {
  setPreference,
  getPreference,
  PreferenceKeys,
  clearPreferences,
  seedPreferences,
  loadPreferences,
} from "../../../utils/userPreferences";

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  localStorage.clear();
});

const refreshUser = vi.fn(async () => {});

beforeEach(() => {
  refreshUser.mockClear();
  localStorage.clear();
  vi.spyOn(useAuthHook, "useAuth").mockReturnValue({
    user: { id: "1", username: "testuser", createdAt: "2025-01-01" },
    token: "test-token",
    isAuthenticated: true,
    isLoading: false,
    login: vi.fn(),
    logout: vi.fn(),
    refreshUser,
  } as any);
});

describe("User settings signed-in devices", () => {
  const thisDevice = {
    id: "s1",
    createdAt: "2026-08-01T10:00:00Z",
    lastSeenAt: "2026-08-07T10:00:00Z",
    userAgent: "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) Chrome/120.0",
    createdFromIp: "10.0.0.2",
    isCurrent: true,
  };
  const otherDevice = {
    id: "s2",
    createdAt: "2026-08-02T10:00:00Z",
    lastSeenAt: "2026-08-06T10:00:00Z",
    userAgent: "Mozilla/5.0 (iPhone; CPU iPhone OS 17_0) Safari/605.1",
    createdFromIp: "10.0.0.3",
    isCurrent: false,
  };

  test("lists each device and marks the current one", async () => {
    vi.spyOn(authServices.authService, "getSessions").mockResolvedValue([thisDevice, otherDevice]);

    render(<UserSettings />);

    expect(await screen.findByText("Chrome on macOS")).toBeTruthy();
    expect(screen.getByText("Safari on iPhone")).toBeTruthy();
    expect(screen.getByText("This device")).toBeTruthy();
  });

  test("shows this device and the four most recent others, with the rest a click away", async () => {
    const others = Array.from({ length: 6 }, (_, i) => ({ ...otherDevice, id: `o${i}` }));
    vi.spyOn(authServices.authService, "getSessions").mockResolvedValue([...others, thisDevice]);

    render(<UserSettings />);

    await screen.findByText("Chrome on macOS");
    expect(screen.getAllByRole("listitem")).toHaveLength(5);
    expect(screen.getAllByRole("listitem")[0].textContent).toContain("This device");

    fireEvent.click(screen.getByRole("button", { name: "Show all 7 devices" }));
    expect(screen.getAllByRole("listitem")).toHaveLength(7);
  });

  test("offers no sign-out button for the current device", async () => {
    vi.spyOn(authServices.authService, "getSessions").mockResolvedValue([thisDevice, otherDevice]);

    render(<UserSettings />);

    await screen.findByText("Chrome on macOS");
    expect(screen.queryByRole("button", { name: /sign out chrome on macos/i })).toBeNull();
    expect(screen.getByRole("button", { name: /sign out safari on iphone/i })).toBeTruthy();
  });

  test("revokes a device and reloads the list", async () => {
    const getSessions = vi
      .spyOn(authServices.authService, "getSessions")
      .mockResolvedValueOnce([thisDevice, otherDevice])
      .mockResolvedValueOnce([thisDevice]);
    const revoke = vi.spyOn(authServices.authService, "revokeSession").mockResolvedValue(undefined);

    render(<UserSettings />);

    fireEvent.click(await screen.findByRole("button", { name: /sign out safari on iphone/i }));

    await waitFor(() => {
      expect(revoke).toHaveBeenCalledWith("s2");
      expect(getSessions).toHaveBeenCalledTimes(2);
    });
    await waitFor(() => {
      expect(screen.queryByText("Safari on iPhone")).toBeNull();
    });
  });

  test("disables sign out everywhere else when this is the only device", async () => {
    vi.spyOn(authServices.authService, "getSessions").mockResolvedValue([thisDevice]);

    render(<UserSettings />);

    await screen.findByText("Chrome on macOS");
    const button = screen.getByRole("button", { name: /sign out everywhere else/i });
    expect((button as HTMLButtonElement).disabled).toBe(true);
  });

  test("signs out everywhere else", async () => {
    vi.spyOn(authServices.authService, "getSessions")
      .mockResolvedValueOnce([thisDevice, otherDevice])
      .mockResolvedValueOnce([thisDevice]);
    const revokeOthers = vi
      .spyOn(authServices.authService, "revokeOtherSessions")
      .mockResolvedValue(1);

    render(<UserSettings />);

    await screen.findByText("Safari on iPhone");
    fireEvent.click(screen.getByRole("button", { name: /sign out everywhere else/i }));

    await waitFor(() => {
      expect(revokeOthers).toHaveBeenCalled();
    });
  });

  test("saves the idle expiry setting", async () => {
    vi.spyOn(authServices.authService, "getSessions").mockResolvedValue([thisDevice]);
    vi.spyOn(authServices.settingsService, "get").mockImplementation(async (key: string) => ({
      key,
      value: key === authServices.SessionSettingKeys.IdleDays ? "30" : "90",
    }));
    const put = vi
      .spyOn(authServices.settingsService, "put")
      .mockResolvedValue({ key: authServices.SessionSettingKeys.IdleDays, value: "7" });

    render(<UserSettings />);

    const input = (await screen.findByLabelText(/sign out after inactivity/i)) as HTMLInputElement;
    await waitFor(() => expect(input.value).toBe("30"));
    fireEvent.change(input, { target: { value: "7" } });
    fireEvent.blur(input);

    await waitFor(() => {
      expect(put).toHaveBeenCalledWith(authServices.SessionSettingKeys.IdleDays, "7");
    });
  });

  test("Enter saves once, the blur after it sends nothing more, and the field keeps focus", async () => {
    vi.spyOn(authServices.authService, "getSessions").mockResolvedValue([thisDevice]);
    let land!: () => void;
    const put = vi.spyOn(authServices.settingsService, "put").mockImplementation(
      () =>
        new Promise((resolve) => {
          land = () => resolve({ key: authServices.SessionSettingKeys.IdleDays, value: "7" });
        }),
    );

    render(<UserSettings />);

    const input = (await screen.findByLabelText(/sign out after inactivity/i)) as HTMLInputElement;
    input.focus();
    fireEvent.change(input, { target: { value: "7" } });
    fireEvent.keyDown(input, { key: "Enter" });
    fireEvent.blur(input);

    expect(put).toHaveBeenCalledTimes(1);
    expect(input.readOnly).toBe(true);
    expect(input.disabled).toBe(false);
    input.focus();
    expect(document.activeElement).toBe(input);
    await act(async () => land());
    expect(input.readOnly).toBe(false);
    fireEvent.blur(input);
    expect(put).toHaveBeenCalledTimes(1);
  });

  test("saves the absolute expiry setting independently of the idle one", async () => {
    vi.spyOn(authServices.authService, "getSessions").mockResolvedValue([thisDevice]);
    const put = vi
      .spyOn(authServices.settingsService, "put")
      .mockResolvedValue({ key: authServices.SessionSettingKeys.MaxDays, value: "180" });

    render(<UserSettings />);

    const input = (await screen.findByLabelText(/however active/i)) as HTMLInputElement;
    fireEvent.change(input, { target: { value: "180" } });
    fireEvent.blur(input);

    await waitFor(() => {
      expect(put).toHaveBeenCalledWith(authServices.SessionSettingKeys.MaxDays, "180");
    });
    expect(put).toHaveBeenCalledTimes(1);
  });

  test("rejects an out-of-range expiry without calling the API", async () => {
    vi.spyOn(authServices.authService, "getSessions").mockResolvedValue([thisDevice]);
    const put = vi.spyOn(authServices.settingsService, "put");

    render(<UserSettings />);

    const input = (await screen.findByLabelText(/sign out after inactivity/i)) as HTMLInputElement;
    fireEvent.change(input, { target: { value: "-1" } });
    fireEvent.blur(input);

    await screen.findByText(/must be an integer between 0/i);
    expect(put).not.toHaveBeenCalled();
  });
});

describe("User settings change password", () => {
  const type = (label: string, value: string) =>
    fireEvent.change(screen.getByLabelText(label), { target: { value } });
  const submit = (confirm = "a-much-longer-password") => {
    type("Current password", "the-old-password");
    type("New password", "a-much-longer-password");
    type("Confirm new password", confirm);
    fireEvent.click(screen.getByRole("button", { name: "Change password" }));
  };

  test("sends nothing while the two new passwords differ", () => {
    vi.spyOn(authServices.authService, "getSessions").mockResolvedValue([]);
    const change = vi.spyOn(authServices.authService, "changePassword");
    render(<UserSettings />);

    submit("a-much-longer-passwort");

    expect(screen.getByRole("alert").textContent).toBe("The new passwords do not match.");
    expect(change).not.toHaveBeenCalled();
  });

  test("shows the API's refusal, then confirms a change and reloads the sessions", async () => {
    const getSessions = vi.spyOn(authServices.authService, "getSessions").mockResolvedValue([]);
    const change = vi
      .spyOn(authServices.authService, "changePassword")
      .mockRejectedValueOnce({ status: 400, message: "The current password is wrong." })
      .mockResolvedValue(undefined);
    render(<UserSettings />);

    submit();
    expect((await screen.findByRole("alert")).textContent).toBe("The current password is wrong.");

    submit();
    expect(await screen.findByText(/Your other sessions were signed out/)).toBeTruthy();
    expect(change).toHaveBeenLastCalledWith("the-old-password", "a-much-longer-password");
    expect(refreshUser).toHaveBeenCalledOnce();
    expect(getSessions).toHaveBeenCalledTimes(2);
    expect((screen.getByLabelText("Current password") as HTMLInputElement).value).toBe("");
  });
});

describe.each([
  ["browser notifications", PreferenceKeys.NotificationsEnabled, true],
  ["enable AI chat bubble", PreferenceKeys.ChatEnabled, true],
  ["submit default on Enter", PreferenceKeys.SubmitDefaultOnEnter, false],
] as const)("User settings preference %s", (label, key, enabledByDefault) => {
  const toggle = () =>
    screen.getByRole("checkbox", { name: new RegExp(label, "i") }) as HTMLInputElement;

  test("is shown at its default when nothing is stored", () => {
    render(<UserSettings />);

    expect(toggle().checked).toBe(enabledByDefault);
  });

  test("reads the stored value on mount", () => {
    setPreference(key, String(!enabledByDefault));

    render(<UserSettings />);

    expect(toggle().checked).toBe(!enabledByDefault);
  });

  test("stores each toggle in the preferences", () => {
    render(<UserSettings />);

    fireEvent.click(toggle());
    expect(getPreference(key)).toBe(String(!enabledByDefault));
    expect(toggle().checked).toBe(!enabledByDefault);

    fireEvent.click(toggle());
    expect(getPreference(key)).toBe(String(enabledByDefault));
    expect(toggle().checked).toBe(enabledByDefault);
  });
});

describe("User settings preferences before they load", () => {
  test("shows no preference switch until the preferences are read", () => {
    clearPreferences();
    render(<UserSettings />);

    expect(screen.queryByRole("checkbox", { name: /browser notifications/i })).toBeNull();
    act(() => seedPreferences({ [PreferenceKeys.NotificationsEnabled]: "false" }));
    const toggle = screen.getByRole("checkbox", { name: /browser notifications/i });
    expect((toggle as HTMLInputElement).checked).toBe(false);
  });
});

describe("User settings appearance", () => {
  test("offers no theme while the stored one could not be read", async () => {
    vi.spyOn(authServices.authService, "getSessions").mockResolvedValue([]);
    vi.spyOn(authServices.preferencesService, "getAll").mockRejectedValue(new Error("offline"));
    vi.spyOn(console, "error").mockImplementation(() => {});
    clearPreferences();
    render(<UserSettings />);

    await act(() => loadPreferences());

    expect(screen.getByText(/could not be read/)).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Default" })).toBeNull();
    expect(screen.queryByRole("button", { name: "Customize colours" })).toBeNull();
  });
});
