import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter, Route, Routes } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { mockApi } from "../testUtils";
import { CaseView } from "./CaseView";

afterEach(() => vi.unstubAllGlobals());

const msg = (id: string, at: string, text: string) => ({ id, direction: "sent", at, text, deliveredText: null, aiVersion: false, status: "Delivered" });

function setup() {
  return render(<MemoryRouter initialEntries={["/cases/c1"]}><Routes><Route path="/cases/:id" element={<CaseView />} /></Routes></MemoryRouter>);
}

describe("CaseView", () => {
  it("pending case shows join code and new code works; load earlier uses oldest at", async () => {
    const f = mockApi([
      ["GET", "/api/cases/c1", 200, { id: "c1", shortId: "C1", status: "pending", otherName: "Sam", joinCode: "111111" }],
      ["POST", "/api/cases/c1/join-code", 200, { joinCode: "222222" }],
      ["GET", /before=/, 200, { messages: [msg("0", "2026-11-01T10:00:00Z", "older")], earlier: false }],
      ["GET", /\/messages$/, 200, { messages: [msg("1", "2026-12-01T10:00:00Z", "newer")], earlier: true }],
    ]);
    setup();
    expect(await screen.findByText("111111")).toBeTruthy();
    await userEvent.click(screen.getByRole("button", { name: "New code" }));
    expect(await screen.findByText("222222")).toBeTruthy();
    await userEvent.click(screen.getByRole("button", { name: "Load earlier" }));
    expect(await screen.findByText("older")).toBeTruthy();
    expect(f.mock.calls.some(([u]) => u === "/api/cases/c1/messages?before=2026-12-01T10%3A00%3A00Z")).toBe(true);
    expect(screen.queryByRole("button", { name: "Load earlier" })).toBeNull();
    const items = screen.getAllByRole("listitem").map((li) => li.textContent);
    expect(items[0]).toContain("older");
  });

  it("shows error alert", async () => {
    mockApi([["GET", /.*/, 404, { error: "Not found" }]]);
    setup();
    expect((await screen.findByRole("alert")).textContent).toBe("We couldn't find that case.");
  });
});
