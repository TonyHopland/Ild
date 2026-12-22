/** What to tell a person about a failure: its message, else `fallback`. */
export function errorMessage(error: unknown, fallback: string): string {
  // Also the API's refusals, which are plain objects rather than Errors.
  const message = (error as { message?: unknown } | null | undefined)?.message;
  if (typeof message === "string" && message) return message;
  if (typeof error === "string") return error;
  return fallback;
}
