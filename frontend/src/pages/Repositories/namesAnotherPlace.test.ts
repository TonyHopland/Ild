import { expect, test } from "vite-plus/test";
import { namesAnotherPlace } from "./namesAnotherPlace";

const GITHUB = ["https://github.com/Example/App.git", "github.com/example/app"] as const;
const AZURE = [
  "https://dev.azure.com/example-org/My%20Project/_git/app",
  "dev.azure.com/example-org/my project/app",
] as const;
const PORT = ["ssh://git@git.example.com:2222/a/app.git", "git.example.com:2222/a/app"] as const;

test.each([
  ["https://github.com/example/app/", GITHUB, false],
  ["git@github.com:Example/App.git", GITHUB, false],
  ["ssh://git@github.com/example/app", GITHUB, false],
  ["git@ssh.dev.azure.com:v3/example-org/My%20Project/app", AZURE, false],
  ["https://git.example.com:2222/a/app", PORT, false],
  ["", GITHUB, false],
  ["https://github.com/example/app-two.git", GITHUB, true],
  ["https://git.example.com/example/app.git", GITHUB, true],
  ["https://git.example.com:3000/a/app", PORT, true],
])("%s against %o: another place is %s", (edited, [url, address], another) => {
  expect(namesAnotherPlace(edited, url, address)).toBe(another);
});
