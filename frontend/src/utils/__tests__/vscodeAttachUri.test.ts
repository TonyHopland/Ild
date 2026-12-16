import { describe, expect, test } from "vite-plus/test";
import { vscodeAttachUri } from "../vscodeAttachUri";

const prefix = "vscode://vscode-remote/attached-container+";

/** Reads the container description back out of the hex in the link, and returns it with the folder that follows. */
function decode(uri: string): { description: unknown; folder: string } {
  expect(uri.startsWith(prefix)).toBe(true);
  const rest = uri.slice(prefix.length);
  const hex = /^[0-9a-f]*/.exec(rest)![0];
  const bytes = Uint8Array.from(hex.match(/../g) ?? [], (h) => parseInt(h, 16));
  return {
    description: JSON.parse(new TextDecoder().decode(bytes)),
    folder: rest.slice(hex.length),
  };
}

describe("vscodeAttachUri", () => {
  test("names the container without a leading slash and opens the folder", () => {
    const { description, folder } = decode(vscodeAttachUri("ild-run-abc", "/ild-run/abc/repo"));
    expect(description).toEqual({ containerName: "ild-run-abc" });
    expect(folder).toBe("/ild-run/abc/repo");
  });

  test("removes a leading slash from the name", () => {
    const { description, folder } = decode(vscodeAttachUri("/ild-run-abc", "/ild-run/abc/repo"));
    expect(description).toEqual({ containerName: "ild-run-abc" });
    expect(folder).toBe("/ild-run/abc/repo");
  });

  test("escapes a folder with spaces", () => {
    expect(decode(vscodeAttachUri("ild-run-abc", "/work/my repo")).folder).toBe("/work/my%20repo");
  });
});
