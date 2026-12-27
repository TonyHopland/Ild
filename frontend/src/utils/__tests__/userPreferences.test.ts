// @vitest-environment jsdom
import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { act, renderHook } from "@testing-library/react";
import * as authServices from "../../services/auth";
import {
  PreferenceKeys,
  clearPreferences,
  getPreference,
  loadPreferences,
  preferencesLoaded,
  setPreference,
  usePreference,
  usePreferencesLoaded,
} from "../userPreferences";
import limits from "../../../test-limits.json";

afterEach(() => {
  vi.restoreAllMocks();
  localStorage.clear();
});

describe("user preferences", () => {
  test("are not loaded until the server answers, and then hold what it holds", async () => {
    clearPreferences();
    let answer!: (all: Record<string, string>) => void;
    vi.spyOn(authServices.preferencesService, "getAll").mockReturnValue(
      new Promise((resolve) => (answer = resolve)),
    );
    const loaded = renderHook(() => usePreferencesLoaded());
    const chat = renderHook(() => usePreference(PreferenceKeys.ChatEnabled));

    const loading = loadPreferences();
    expect(loaded.result.current).toBe(false);
    await act(async () => {
      answer({ [PreferenceKeys.ChatEnabled]: "false" });
      await loading;
    });

    expect(loaded.result.current).toBe(true);
    expect(chat.result.current).toBe("false");
  });

  test("a read that fails still loads, with every setting at its default", async () => {
    clearPreferences();
    vi.spyOn(authServices.preferencesService, "getAll").mockRejectedValue(new Error("offline"));
    vi.spyOn(console, "error").mockImplementation(() => {});

    await loadPreferences();

    expect(preferencesLoaded()).toBe(true);
    expect(getPreference(PreferenceKeys.ChatEnabled)).toBeUndefined();
  });

  test("saves each change, one at a time per key and in order, and skips a value it already has", async () => {
    clearPreferences();
    vi.spyOn(authServices.preferencesService, "getAll").mockResolvedValue({});
    await loadPreferences();
    const sent: string[] = [];
    let release!: () => void;
    const put = vi
      .spyOn(authServices.preferencesService, "put")
      .mockImplementationOnce(async (_key, value) => {
        sent.push(value);
        await new Promise<void>((resolve) => (release = resolve));
      })
      .mockImplementation(async (_key, value) => {
        sent.push(value);
      });

    setPreference(PreferenceKeys.ChatEnabled, "false");
    setPreference(PreferenceKeys.ChatEnabled, "true");
    setPreference(PreferenceKeys.ChatEnabled, "true");
    expect(getPreference(PreferenceKeys.ChatEnabled)).toBe("true");

    await vi.waitFor(() => expect(sent).toEqual(["false"]), { timeout: limits.waitTimeoutMs });
    release();
    await vi.waitFor(() => expect(sent).toEqual(["false", "true"]), {
      timeout: limits.waitTimeoutMs,
    });
    expect(put).toHaveBeenCalledTimes(2);
  });

  test("carries a setting kept in this browser over once, unless the server already has one, and removes it here", async () => {
    clearPreferences();
    localStorage.setItem("ild_chat_enabled", "false");
    localStorage.setItem("ild_notifications_enabled", "false");
    localStorage.setItem("auth_token", "kept");
    vi.spyOn(authServices.preferencesService, "getAll").mockResolvedValue({
      [PreferenceKeys.NotificationsEnabled]: "true",
    });
    const put = vi.spyOn(authServices.preferencesService, "put").mockResolvedValue();

    await loadPreferences();

    expect(getPreference(PreferenceKeys.ChatEnabled)).toBe("false");
    expect(getPreference(PreferenceKeys.NotificationsEnabled)).toBe("true");
    await vi.waitFor(() => expect(put).toHaveBeenCalledWith(PreferenceKeys.ChatEnabled, "false"), {
      timeout: limits.waitTimeoutMs,
    });
    expect(put).toHaveBeenCalledTimes(1);
    await vi.waitFor(() => expect(localStorage.getItem("ild_chat_enabled")).toBeNull(), {
      timeout: limits.waitTimeoutMs,
    });
    expect(localStorage.getItem("ild_notifications_enabled")).toBeNull();
    // Only settings move: the sign-in itself stays in the browser.
    expect(localStorage.getItem("auth_token")).toBe("kept");
  });

  test("sign-out forgets them, and a load still out for the earlier sign-in installs nothing", async () => {
    clearPreferences();
    let answer!: (all: Record<string, string>) => void;
    vi.spyOn(authServices.preferencesService, "getAll").mockReturnValue(
      new Promise((resolve) => (answer = resolve)),
    );
    const loading = loadPreferences();

    clearPreferences();
    answer({ [PreferenceKeys.ChatEnabled]: "false" });
    await loading;

    expect(preferencesLoaded()).toBe(false);
    expect(getPreference(PreferenceKeys.ChatEnabled)).toBeUndefined();
  });

  test("a carried-over value goes out with the load itself, in one change", async () => {
    clearPreferences();
    localStorage.setItem("ild_chat_enabled", "false");
    vi.spyOn(authServices.preferencesService, "getAll").mockResolvedValue({});
    vi.spyOn(authServices.preferencesService, "put").mockResolvedValue();
    const seen: Array<[boolean, string | undefined]> = [];
    const loaded = renderHook(() => {
      const state: [boolean, string | undefined] = [
        usePreferencesLoaded(),
        usePreference(PreferenceKeys.ChatEnabled),
      ];
      seen.push(state);
      return state;
    });

    await act(async () => loadPreferences());

    expect(loaded.result.current).toEqual([true, "false"]);
    // Never loaded with the setting still at its default.
    expect(seen).not.toContainEqual([true, undefined]);
  });

  test("a read that fails carries nothing over and leaves the browser's copy for next time", async () => {
    clearPreferences();
    localStorage.setItem("ild_chat_enabled", "false");
    vi.spyOn(authServices.preferencesService, "getAll").mockRejectedValue(new Error("offline"));
    const put = vi.spyOn(authServices.preferencesService, "put").mockResolvedValue();
    vi.spyOn(console, "error").mockImplementation(() => {});

    await loadPreferences();

    expect(preferencesLoaded()).toBe(true);
    expect(getPreference(PreferenceKeys.ChatEnabled)).toBeUndefined();
    expect(put).not.toHaveBeenCalled();
    expect(localStorage.getItem("ild_chat_enabled")).toBe("false");
  });

  test("a browser copy whose save fails stays in the browser", async () => {
    clearPreferences();
    localStorage.setItem("ild_chat_enabled", "false");
    vi.spyOn(authServices.preferencesService, "getAll").mockResolvedValue({});
    const put = vi
      .spyOn(authServices.preferencesService, "put")
      .mockRejectedValue(new Error("500"));
    vi.spyOn(console, "error").mockImplementation(() => {});

    await loadPreferences();

    await vi.waitFor(() => expect(put).toHaveBeenCalled(), { timeout: limits.waitTimeoutMs });
    await new Promise((r) => setTimeout(r, 0));
    expect(localStorage.getItem("ild_chat_enabled")).toBe("false");
  });

  test("saves still queued at sign-out are not sent", async () => {
    clearPreferences();
    vi.spyOn(authServices.preferencesService, "getAll").mockResolvedValue({});
    await loadPreferences();
    let release!: () => void;
    const put = vi
      .spyOn(authServices.preferencesService, "put")
      .mockImplementationOnce(() => new Promise<void>((resolve) => (release = resolve)))
      .mockResolvedValue();

    setPreference(PreferenceKeys.ChatEnabled, "false");
    setPreference(PreferenceKeys.ChatEnabled, "true");
    await vi.waitFor(() => expect(put).toHaveBeenCalledTimes(1), { timeout: limits.waitTimeoutMs });

    clearPreferences();
    release();
    await new Promise((r) => setTimeout(r, 0));
    expect(put).toHaveBeenCalledTimes(1);
  });
});
