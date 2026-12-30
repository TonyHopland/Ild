import { useState } from "react";
import { useNavigate } from "react-router";
import { useAuth } from "../../hooks/useAuth";

export default function Login() {
  const [username, setUsername] = useState("");
  const [password, setPassword] = useState("");
  const [error, setError] = useState("");
  const [isLoading, setIsLoading] = useState(false);
  const { login } = useAuth();
  const navigate = useNavigate();

  const handleSubmit = async (e: React.FormEvent) => {
    e.preventDefault();
    setError("");
    setIsLoading(true);

    try {
      await login(username, password);
      await navigate("/taskboard", { replace: true });
    } catch (err) {
      const message = err instanceof Error ? err.message : "Invalid credentials. Please try again.";
      setError(message || "Invalid credentials. Please try again.");
    } finally {
      setIsLoading(false);
    }
  };

  return (
    <div className="login-page">
      <div className="login-container">
        <h1 className="login-title">ILD</h1>
        <p className="login-subtitle">Sign in to continue</p>
        <form className="login-form" onSubmit={handleSubmit}>
          <div className="form-group">
            <label htmlFor="username">Username</label>
            <input
              id="username"
              type="text"
              value={username}
              onChange={(e) => setUsername(e.target.value)}
              required
              autoComplete="username"
            />
          </div>
          <div className="form-group">
            <label htmlFor="password">Password</label>
            <input
              id="password"
              type="password"
              value={password}
              onChange={(e) => setPassword(e.target.value)}
              required
              autoComplete="current-password"
            />
          </div>
          {error && <div className="login-error">{error}</div>}
          <button type="submit" className="btn btn-primary btn-login" disabled={isLoading}>
            {isLoading ? "Signing in..." : "Sign In"}
          </button>
        </form>
      </div>
      <style>{`
        .login-page {
          display: flex;
          align-items: center;
          justify-content: center;
          min-height: 100vh;
          background-color: var(--bg);
        }

        .login-container {
          width: 100%;
          max-width: 360px;
          padding: 2rem;
        }

        .login-title {
          font-size: 2rem;
          font-weight: 700;
          color: var(--text);
          text-align: center;
          margin-bottom: 0.25rem;
        }

        .login-subtitle {
          font-size: 0.875rem;
          color: var(--text-3);
          text-align: center;
          margin-bottom: 2rem;
        }

        .login-form {
          display: flex;
          flex-direction: column;
          gap: 1rem;
        }

        .login-form .form-group label {
          display: block;
          font-size: 0.75rem;
          color: var(--text-2);
          margin-bottom: 0.25rem;
        }

        .login-form .form-group input {
          width: 100%;
          padding: 0.625rem 0.75rem;
          background-color: var(--surface);
          border: 1px solid var(--border);
          border-radius: 0.375rem;
          color: var(--text);
          font-size: 0.875rem;
        }

        .login-form .form-group input:focus {
          outline: none;
          border-color: var(--accent);
        }

        .login-error {
          font-size: 0.8rem;
          color: var(--danger-text);
          text-align: center;
        }

        .btn-login {
          width: 100%;
          padding: 0.625rem;
          font-size: 0.875rem;
        }
      `}</style>
    </div>
  );
}
