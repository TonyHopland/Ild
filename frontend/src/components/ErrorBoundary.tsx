import { Component, type ErrorInfo, type ReactNode } from "react";
import { useLocation } from "react-router";

interface Props {
  children: ReactNode;
  fallback?: (error: Error, reset: () => void) => ReactNode;
}

interface State {
  error: Error | null;
}

export class ErrorBoundary extends Component<Props, State> {
  state: State = { error: null };

  static getDerivedStateFromError(error: Error): State {
    return { error };
  }

  componentDidCatch(error: Error, info: ErrorInfo): void {
    // eslint-disable-next-line no-console
    console.error("ErrorBoundary caught:", error, info);
  }

  reset = (): void => {
    this.setState({ error: null });
  };

  render(): ReactNode {
    if (this.state.error) {
      if (this.props.fallback) {
        return this.props.fallback(this.state.error, this.reset);
      }
      return (
        <div role="alert" style={{ padding: "2rem", color: "#a00" }}>
          <h2>Something went wrong</h2>
          <pre style={{ whiteSpace: "pre-wrap", fontSize: "0.875rem" }}>
            {this.state.error.message}
          </pre>
          <button type="button" className="btn btn-primary" onClick={this.reset}>
            Try again
          </button>
        </div>
      );
    }
    return this.props.children;
  }
}

/** What a crashed route or section shows in its place; the rest of the app stays usable. */
export function inlineErrorFallback(error: Error, reset: () => void): ReactNode {
  return (
    <div role="alert" className="route-error">
      <h2>Something went wrong</h2>
      <pre>{error.message}</pre>
      <button type="button" className="btn btn-primary" onClick={reset}>
        Try again
      </button>
    </div>
  );
}

/** A boundary around one route's page: moving to another path clears the error. */
export function RouteBoundary({ children }: { children: ReactNode }) {
  const { pathname } = useLocation();
  return (
    <ErrorBoundary key={pathname} fallback={inlineErrorFallback}>
      {children}
    </ErrorBoundary>
  );
}
