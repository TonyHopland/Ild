import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { render, screen, cleanup, waitFor, fireEvent } from "@testing-library/react";
import AgentInstructionsSettings from "./AgentInstructionsSettings";
import { AgentInstructionSettingKeys, settingsService } from "../../../services/auth";

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

const box = (name: string) => screen.getByRole("textbox", { name }) as HTMLTextAreaElement;
const save = (name: string) =>
  screen.getByRole("button", { name: `Save: ${name}` }) as HTMLButtonElement;

describe("Agent instructions", () => {
  test("shows the stored text, saves an edit and reports a refused one", async () => {
    vi.spyOn(settingsService, "get").mockImplementation(async (key: string) => ({
      key,
      value: key === AgentInstructionSettingKeys.Comment ? "Be brief." : "",
    }));
    const put = vi
      .spyOn(settingsService, "put")
      .mockImplementationOnce(async (key, value) => ({ key, value }))
      .mockRejectedValueOnce({ status: 400, message: "too long" });

    render(<AgentInstructionsSettings />);
    const comment = "Commenting on a pull request or an issue";
    await waitFor(() => expect(box(comment).value).toBe("Be brief."));
    expect(save(comment).disabled).toBe(true);

    fireEvent.change(box(comment), { target: { value: "Be kind." } });
    fireEvent.click(save(comment));
    await waitFor(() => expect(save(comment).disabled).toBe(true));
    expect(put).toHaveBeenCalledWith(AgentInstructionSettingKeys.Comment, "Be kind.");

    fireEvent.change(box("Naming a chat"), { target: { value: "Short." } });
    fireEvent.click(save("Naming a chat"));
    expect((await screen.findByRole("alert")).textContent).toBe("too long");
  });

  test("a text that cannot be read is reported, and its box stays shut", async () => {
    vi.spyOn(settingsService, "get").mockRejectedValue({ status: 500, message: "database down" });

    render(<AgentInstructionsSettings />);

    expect(await screen.findAllByText("Could not load: database down")).toHaveLength(4);
    expect(box("Naming a chat").disabled).toBe(true);
  });
});
