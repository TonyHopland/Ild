import { useState, useEffect, useCallback, createContext, useContext } from "react";
import { ApiError, User, AuthState } from "../types";
import { authService } from "../services/auth";
import { AUTH_UNAUTHORIZED_EVENT } from "../services/api";

const AUTH_RETRY_MS = 3000;

const AuthContext = createContext<AuthState | null>(null);

export function useProvideAuth(): AuthState {
  const [user, setUser] = useState<User | null>(authService.getUser());
  const [token, setToken] = useState<string | null>(authService.getToken());
  const [isLoading, setIsLoading] = useState(true);
  const [notAnswering, setNotAnswering] = useState(false);

  const clear = useCallback(() => {
    authService.clearAuth();
    setUser(null);
    setToken(null);
  }, []);

  // Validate any persisted token against the backend on mount. Only a 401 says
  // the session is over: any other failure is asked again until it is answered.
  useEffect(() => {
    let cancelled = false;
    let retry: ReturnType<typeof setTimeout> | undefined;
    const init = async () => {
      const storedToken = authService.getToken();
      if (!storedToken) {
        setIsLoading(false);
        return;
      }
      try {
        const me = await authService.getMe();
        if (cancelled) return;
        setUser(me);
        setToken(storedToken);
      } catch (error) {
        if (cancelled) return;
        if ((error as Partial<ApiError> | null)?.status !== 401) {
          setNotAnswering(true);
          retry = setTimeout(() => void init(), AUTH_RETRY_MS);
          return;
        }
        clear();
      }
      setIsLoading(false);
    };
    void init();
    return () => {
      cancelled = true;
      clearTimeout(retry);
    };
  }, [clear]);

  // Any 401 from the API client tears down the session; the router will
  // render <Login> because isAuthenticated flips to false.
  useEffect(() => {
    const onUnauthorized = () => clear();
    window.addEventListener(AUTH_UNAUTHORIZED_EVENT, onUnauthorized);
    return () => window.removeEventListener(AUTH_UNAUTHORIZED_EVENT, onUnauthorized);
  }, [clear]);

  const login = useCallback(async (username: string, password: string) => {
    const result = await authService.login(username, password);
    authService.setAuth(result.user, result.token);
    setUser(result.user);
    setToken(result.token);
  }, []);

  const logout = useCallback(async () => {
    try {
      await authService.logout();
    } finally {
      clear();
    }
  }, [clear]);

  // A failed read leaves the user as it was; whoever asked has already done its work.
  const refreshUser = useCallback(async () => {
    try {
      setUser(await authService.getMe());
    } catch (error) {
      console.error("Could not read the signed-in user", error);
    }
  }, []);

  return {
    user,
    token,
    isAuthenticated: !!user && !!token,
    isLoading,
    notAnswering,
    login,
    logout,
    refreshUser,
  };
}

export function useAuth(): AuthState {
  const context = useContext(AuthContext);
  if (!context) {
    throw new Error("useAuth must be used within an AuthProvider");
  }
  return context;
}

export { AuthContext };
