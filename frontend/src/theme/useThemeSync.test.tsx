import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { act, renderHook } from "@testing-library/react";
import { preferencesService } from "../services/auth";
import {
  PreferenceKeys,
  clearPreferences,
  loadPreferences,
  setPreference,
} from "../utils/userPreferences";
import { THEME_CACHE_KEY, applyCachedTheme } from "./applyTheme";
import { serializeTheme, themeOf } from "./themeChoice";
import { useThemeSync } from "./useThemeSync";

const forest = serializeTheme({ preset: "forest" });
const accent = () => document.documentElement.style.getPropertyValue("--accent");

function cache(value: string) {
  localStorage.setItem(THEME_CACHE_KEY, JSON.stringify({ value }));
  applyCachedTheme();
}

afterEach(() => {
  clearPreferences();
  cache("");
  localStorage.clear();
  vi.restoreAllMocks();
});

describe("the theme preference", () => {
  test("applies what the server holds over the cached theme, and caches it", async () => {
    clearPreferences();
    cache(serializeTheme({ preset: "midnight" }));
    vi.spyOn(preferencesService, "getAll").mockResolvedValue({
      [PreferenceKeys.Theme]: forest,
    });
    renderHook(() => useThemeSync());

    await act(() => loadPreferences());

    expect(accent()).toBe(themeOf({ preset: "forest" }).vars["--accent"]);
    expect(JSON.parse(localStorage.getItem(THEME_CACHE_KEY)!).value).toBe(forest);
  });

  test("is the default once the server says none is set", async () => {
    clearPreferences();
    cache(forest);
    vi.spyOn(preferencesService, "getAll").mockResolvedValue({});
    renderHook(() => useThemeSync());

    await act(() => loadPreferences());

    expect(accent()).toBe("");
    expect(localStorage.getItem(THEME_CACHE_KEY)).toBeNull();
  });

  test("stays the cached one signed out and when the read fails", async () => {
    clearPreferences();
    cache(forest);
    vi.spyOn(preferencesService, "getAll").mockRejectedValue(new Error("offline"));
    vi.spyOn(console, "error").mockImplementation(() => {});
    renderHook(() => useThemeSync());

    await act(() => loadPreferences());
    act(() => clearPreferences());

    expect(accent()).not.toBe("");
    expect(localStorage.getItem(THEME_CACHE_KEY)).not.toBeNull();
  });

  test("applies and saves a new choice at once", async () => {
    clearPreferences();
    vi.spyOn(preferencesService, "getAll").mockResolvedValue({});
    const put = vi.spyOn(preferencesService, "put").mockResolvedValue(undefined);
    renderHook(() => useThemeSync());
    await act(() => loadPreferences());

    act(() => setPreference(PreferenceKeys.Theme, forest));

    expect(accent()).not.toBe("");
    await vi.waitFor(() => expect(put).toHaveBeenCalledWith(PreferenceKeys.Theme, forest));
  });
});
