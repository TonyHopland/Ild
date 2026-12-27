import { Component, type ErrorInfo, type ReactNode } from "react";
import { useLocation } from "react-router";

interface Props {
  children: ReactNode;
  fallback?: (error: Error, reset: () => void) => ReactNode;
  /** Changing it while an error shows clears the error and renders the children again. */
  resetKey?: unknown;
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

  componentDidUpdate(prev: Props): void {
    if (this.state.error && prev.resetKey !== this.props.resetKey) this.reset();
  }

  reset = (): void => {
    this.setState({ error: null });
  };

  render(): ReactNode {
    const { error } = this.state;
    if (error) return (this.props.fallback ?? inlineErrorFallback)(error, this.reset);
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

/**
 * A boundary around one route's page: moving to another path clears the error.
 * The page itself is not remounted when only the path changes, so a page that
 * serves several paths (an open work item, a chat) keeps its state.
 */
export function RouteBoundary({ children }: { children: ReactNode }) {
  const { pathname } = useLocation();
  return <ErrorBoundary resetKey={pathname}>{children}</ErrorBoundary>;
}
