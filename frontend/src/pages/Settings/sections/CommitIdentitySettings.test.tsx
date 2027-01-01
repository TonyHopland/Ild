import { afterEach, expect, test, vi } from "vite-plus/test";
import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import CommitIdentitySettings from "./CommitIdentitySettings";
import { settingsService } from "../../../services/auth";

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

const fallback = { name: "ILD Developer", email: "ild@localhost" };

test("saves the two fields together, and saves them emptied again", async () => {
  vi.spyOn(settingsService, "getCommitIdentity").mockResolvedValue({
    name: "",
    email: "",
    fallback,
  });
  const save = vi
    .spyOn(settingsService, "saveCommitIdentity")
    .mockImplementation(async (name, email) => ({ name, email, fallback }));
  render(<CommitIdentitySettings />);
  const name = (await screen.findByPlaceholderText("ILD Developer")) as HTMLInputElement;
  const email = screen.getByLabelText("Commit email") as HTMLInputElement;

  for (const [typedName, typedEmail] of [
    ["Ada", "ada@example.test"],
    ["", ""],
  ]) {
    fireEvent.change(name, { target: { value: typedName } });
    fireEvent.change(email, { target: { value: typedEmail } });
    fireEvent.click(screen.getByRole("button", { name: "Save" }));

    await screen.findByRole("status");
    expect(save).toHaveBeenLastCalledWith(typedName, typedEmail);
    expect(email.value).toBe(typedEmail);
  }
});
