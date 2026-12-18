import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter, Route, Routes } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { mockApi } from "../testUtils";
import { SignIn, safeNext } from "./SignIn";

afterEach(() => vi.unstubAllGlobals());

function setup() {
  return render(
    <MemoryRouter initialEntries={["/signin"]}>
      <Routes>
        <Route path="/signin" element={<SignIn />} />
        <Route path="/" element={<p>home</p>} />
        <Route path="/cases/9" element={<p>case nine</p>} />
      </Routes>
    </MemoryRouter>,
  );
}

describe("SignIn", () => {
  it("shows code step after phone submit", async () => {
    const f = mockApi([["POST", "/api/auth/code", 200, { message: "Code sent." }]]);
    setup();
    await userEvent.type(screen.getByLabelText("Mobile number"), "2075550100");
    await userEvent.click(screen.getByRole("button", { name: "Send code" }));
    expect(await screen.findByLabelText("Code")).toBeTruthy();
    expect(screen.getByText("Code sent.")).toBeTruthy();
    expect(JSON.parse(f.mock.calls[0][1]!.body as string)).toEqual({ phone: "2075550100", mode: "signin" });
    expect(screen.getByRole("button", { name: "Resend code" })).toBeTruthy();
    await userEvent.click(screen.getByRole("button", { name: "Use a different number" }));
    expect(screen.getByLabelText("Mobile number")).toBeTruthy();
  });

  it("navigates to next after verify", async () => {
    mockApi([
      ["POST", "/api/auth/code", 200, { message: "ok" }],
      ["POST", "/api/auth/verify", 200, { next: "/app/cases/9" }],
    ]);
    setup();
    await userEvent.type(screen.getByLabelText("Mobile number"), "2075550100");
    await userEvent.click(screen.getByRole("button", { name: "Send code" }));
    await userEvent.type(await screen.findByLabelText("Code"), "123456");
    await userEvent.click(screen.getByRole("button", { name: "Sign in" }));
    expect(await screen.findByText("case nine")).toBeTruthy();
  });

  it("shows server errors in an alert", async () => {
    mockApi([["POST", "/api/auth/code", 429, { error: "Slow down." }]]);
    setup();
    await userEvent.type(screen.getByLabelText("Mobile number"), "2075550100");
    await userEvent.click(screen.getByRole("button", { name: "Send code" }));
    expect((await screen.findByRole("alert")).textContent).toBe("Slow down.");
  });

  it("only follows safe next values", () => {
    expect(safeNext("/app/")).toBe("/app/");
    expect(safeNext("//evil.com")).toBe("/app/");
    expect(safeNext("/app//evil.com")).toBe("/app/");
    expect(safeNext("/app/\\evil")).toBe("/app/");
    expect(safeNext("https://evil.com")).toBe("/app/");
    expect(safeNext(undefined)).toBe("/app/");
  });
});
