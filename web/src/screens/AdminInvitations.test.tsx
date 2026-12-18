import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter, Route, Routes } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { Me, Shell } from "../Shell";
import { mockApi } from "../testUtils";
import { AdminInvitations } from "./AdminInvitations";

afterEach(() => vi.unstubAllGlobals());

const me = (o: Partial<Me> = {}): Me => ({ name: "Op", phone: "+12075550100", isOperator: true, textsPaused: false, ...o });
const inv = { code: "OLD111", note: "Smith family", createdAt: "2026-12-01T10:00:00Z", expiresAt: "2026-12-08T10:00:00Z", status: "used", usedByName: "Sam", usedAt: "2026-12-02T10:00:00Z", caseShortId: "AB12" };

function setup() {
  return render(
    <MemoryRouter initialEntries={["/admin/invitations"]}>
      <Routes>
        <Route element={<Shell />}>
          <Route path="/admin/invitations" element={<AdminInvitations />} />
        </Route>
      </Routes>
    </MemoryRouter>,
  );
}

describe("AdminInvitations", () => {
  it("creates a code and lists it", async () => {
    const fetchMock = mockApi([
      ["GET", "/api/me", 200, me()],
      ["GET", "/api/admin/invitations", 200, [inv]],
      ["POST", "/api/admin/invitations", 201, { code: "NEW999", expiresAt: "2026-12-30T10:00:00Z" }],
    ]);
    setup();
    expect(await screen.findByText("OLD111")).toBeTruthy();
    expect(screen.getByText(/Sam/)).toBeTruthy();
    expect(screen.getByText(/#AB12/)).toBeTruthy();
    await userEvent.type(screen.getByLabelText(/note/i), "Jones");
    await userEvent.click(screen.getByRole("button", { name: "Create invitation" }));
    expect(await screen.findByText(/with invitation code NEW999/)).toBeTruthy();
    const post = fetchMock.mock.calls.find(([, i]) => i?.method === "POST")!;
    expect(JSON.parse(post[1]!.body as string)).toEqual({ note: "Jones" });
    expect(screen.getByRole("button", { name: "Copy" })).toBeTruthy();
  });

  it("shows an error when creation fails", async () => {
    mockApi([
      ["GET", "/api/me", 200, me()],
      ["GET", "/api/admin/invitations", 200, []],
      ["POST", "/api/admin/invitations", 400, { error: "Note too long" }],
    ]);
    setup();
    await userEvent.click(await screen.findByRole("button", { name: "Create invitation" }));
    expect((await screen.findByRole("alert")).textContent).toContain("Note too long");
  });

  it("non-operator sees Not available", async () => {
    mockApi([["GET", "/api/me", 200, me({ isOperator: false })]]);
    setup();
    expect(await screen.findByText("Not available")).toBeTruthy();
  });

  it("403 from the API shows Not available", async () => {
    mockApi([["GET", "/api/me", 200, me()], ["GET", "/api/admin/invitations", 403, { error: "Forbidden" }]]);
    setup();
    expect(await screen.findByText("Not available")).toBeTruthy();
  });
});
