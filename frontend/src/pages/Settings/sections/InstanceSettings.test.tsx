import { afterEach, expect, test, vi } from "vite-plus/test";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import InstanceSettings from "./InstanceSettings";
import { instanceService } from "../../../services/instance";
import type { InstanceInfo } from "../../../types";

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

const instance: InstanceInfo = {
  name: "Laptop",
  nameFromEnvironment: false,
  url: null,
  sameName: [],
  hasOthers: false,
};

async function nameField(read: Partial<InstanceInfo> = {}) {
  vi.spyOn(instanceService, "get").mockResolvedValue({ ...instance, ...read });
  render(<InstanceSettings />);
  const field = (await screen.findByLabelText("Name")) as HTMLInputElement;
  await waitFor(() => expect(field.value).toBe("Laptop"));
  return field;
}

test("an emptied name is saved as the field is left, and shows the default the server gave it", async () => {
  const rename = vi
    .spyOn(instanceService, "rename")
    .mockResolvedValue({ ...instance, name: "example-host" });
  const field = await nameField();

  fireEvent.blur(field);
  expect(rename).not.toHaveBeenCalled();
  fireEvent.change(field, { target: { value: "" } });
  fireEvent.blur(field);

  await waitFor(() => expect(field.value).toBe("example-host"));
  expect(rename).toHaveBeenCalledWith("");
});

test("a refused name stays in the field with the reason", async () => {
  vi.spyOn(instanceService, "rename").mockRejectedValue({ status: 503, message: "Not now" });
  const field = await nameField();

  fireEvent.change(field, { target: { value: "Desktop" } });
  fireEvent.blur(field);

  expect((await screen.findByRole("alert")).textContent).toContain("Not now");
  expect(field.value).toBe("Desktop");
});

test("a name from the environment cannot be edited", async () => {
  const field = await nameField({ nameFromEnvironment: true });

  expect(field.readOnly).toBe(true);
  expect(screen.getByText("ILD_INSTANCE_NAME")).toBeTruthy();
});
