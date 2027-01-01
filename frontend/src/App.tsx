import { lazy, Suspense, useEffect } from "react";
import { BrowserRouter, Routes, Route, Navigate } from "react-router";
import { AuthContext, useProvideAuth, useAuth } from "./hooks/useAuth";
import Header from "./components/Header";
import { EnvironmentPasswordBanner } from "./components/EnvironmentPasswordWarning";
import Footer from "./components/Footer";
import MobileTabBar from "./components/MobileNav";
import { useRequestNotifications } from "./hooks/useRequestNotifications";
import { useIsMobile } from "./hooks/useIsMobile";
import { clearPreferences, loadPreferences } from "./utils/userPreferences";
import ChatBubble from "./components/ChatBubble";
import { AppProviders } from "./AppProviders";
import { ErrorBoundary, RouteBoundary } from "./components/ErrorBoundary";
import Login from "./pages/Login";
import Taskboard from "./pages/Taskboard";
import NeedsYou from "./pages/NeedsYou";
const LoopEditor = lazy(() => import("./pages/LoopEditor"));
import Analytics from "./pages/Analytics";
import Chat from "./pages/Chat";
import Settings from "./pages/Settings";
import { adminPageRedirects } from "./utils/legacyRoutes";
import "./App.css";
import { useThemeSync } from "./theme/useThemeSync";

/** Browser notifications for what waits for the user, from wherever in the app they are. */
function RequestNotifications() {
  useRequestNotifications();
  return null;
}

function ProtectedRoute({ children }: { children: React.ReactNode }) {
  const { isAuthenticated } = useAuth();
  if (!isAuthenticated) {
    return <Navigate to="/login" replace />;
  }
  // A crash in one page stays in that page: the header and the tab bar remain.
  return <RouteBoundary>{children}</RouteBoundary>;
}

function AppRoutes() {
  const { isAuthenticated, isLoading, notAnswering } = useAuth();
  const isMobile = useIsMobile();
  useThemeSync();

  // The signed-in user's preferences are read once per sign-in and forgotten on
  // sign-out, so the next user to sign in here starts from their own.
  useEffect(() => {
    if (isLoading) return;
    if (isAuthenticated) void loadPreferences();
    else clearPreferences();
  }, [isAuthenticated, isLoading]);

  if (isLoading) {
    return (
      <div className="page-container">
        {notAnswering ? <p role="alert">ILD is not answering. Retrying…</p> : <p>Loading...</p>}
      </div>
    );
  }

  if (!isAuthenticated) {
    return (
      <Routes>
        <Route path="/login" element={<Login />} />
        <Route path="*" element={<Navigate to="/login" replace />} />
      </Routes>
    );
  }

  return (
    <AppProviders>
      <div className="app">
        <RequestNotifications />
        <Header />
        <EnvironmentPasswordBanner />
        <main className="app-main">
          <Routes>
            <Route path="/" element={<Navigate to="/taskboard" replace />} />
            <Route
              path="/taskboard"
              element={
                <ProtectedRoute>
                  <Taskboard />
                </ProtectedRoute>
              }
            />
            <Route
              path="/taskboard/:workItemId"
              element={
                <ProtectedRoute>
                  <Taskboard />
                </ProtectedRoute>
              }
            />
            <Route
              path="/needs-you"
              element={
                <ProtectedRoute>
                  <NeedsYou />
                </ProtectedRoute>
              }
            />
            <Route
              path="/loop-editor/:templateId?"
              element={
                <ProtectedRoute>
                  <Suspense
                    fallback={
                      <div className="page-container">
                        <p>Loading...</p>
                      </div>
                    }
                  >
                    <LoopEditor />
                  </Suspense>
                </ProtectedRoute>
              }
            />
            <Route
              path="/analytics"
              element={
                <ProtectedRoute>
                  <Analytics />
                </ProtectedRoute>
              }
            />
            <Route
              path="/chat"
              element={
                <ProtectedRoute>
                  <Chat />
                </ProtectedRoute>
              }
            />
            <Route
              path="/chat/schedules"
              element={
                <ProtectedRoute>
                  <Chat view="schedules" />
                </ProtectedRoute>
              }
            />
            <Route
              path="/chat/:chatId"
              element={
                <ProtectedRoute>
                  <Chat />
                </ProtectedRoute>
              }
            />
            <Route
              path="/settings"
              element={
                <ProtectedRoute>
                  <Settings />
                </ProtectedRoute>
              }
            />
            <Route
              path="/settings/:section"
              element={
                <ProtectedRoute>
                  <Settings />
                </ProtectedRoute>
              }
            />
            {adminPageRedirects}
            <Route path="*" element={<Navigate to="/taskboard" replace />} />
          </Routes>
        </main>
        {/* A phone navigates by the tab bar and has no room for the footer. */}
        {isMobile ? <MobileTabBar /> : <Footer />}
        <ChatBubble />
      </div>
    </AppProviders>
  );
}

export default function App() {
  const auth = useProvideAuth();

  return (
    <AuthContext.Provider value={auth}>
      <ErrorBoundary>
        <BrowserRouter>
          <AppRoutes />
        </BrowserRouter>
      </ErrorBoundary>
    </AuthContext.Provider>
  );
}
