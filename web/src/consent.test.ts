import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { expect, it } from "vitest";
import { CONSENT_WEB } from "./consent";

it("consent text matches ConsentText.Web", () => {
  const cs = readFileSync(resolve(__dirname, "../../src/CourtModerator.Api/Auth/ConsentText.cs"), "utf8");
  const m = cs.match(/public const string Web = "((?:[^"\\]|\\.)*)";/);
  expect(m).not.toBeNull();
  expect(CONSENT_WEB).toBe(m![1]);
});
