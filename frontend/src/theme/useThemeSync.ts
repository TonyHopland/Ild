import { useEffect } from "react";
import { PreferenceKeys, usePreference, usePreferencesRead } from "../utils/userPreferences";
import { setSavedTheme } from "./applyTheme";

/**
 * Follows the user's theme preference. Until the server has been read, the cached theme stays:
 * signed out, and after a read that failed, nothing says the user chose another.
 */
export function useThemeSync(): void {
  const stored = usePreference(PreferenceKeys.Theme);
  const read = usePreferencesRead();
  useEffect(() => {
    if (stored !== undefined || read) setSavedTheme(stored);
  }, [stored, read]);
}
