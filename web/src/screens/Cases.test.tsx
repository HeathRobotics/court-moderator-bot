import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter, Route, Routes, useSearchParams } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { CONSENT_WEB } from "../consent";
import { Me, Shell } from "../Shell";
import { mockApi } from "../testUtils";
import { Cases, JoinCase } from "./Cases";

afterEach(() => vi.unstubAllGlobals());

function NewMarker() {
  const [p] = useSearchParams();
  return <p>new case {p.get("invite")}</p>;
}

const me = (o: Partial<Me> = {}): Me => ({ name: "Pat", phone: "+12075550100", isOperator: false, textsPaused: false, ...o });
const c = (id: string, other: string) => ({ id, shortId: id.toUpperCase(), status: "active", otherName: other, role: "Inviter" });

function setup(url = "/") {
  return render(
    <MemoryRouter initialEntries={[url]}>
      <Routes>
        <Route element={<Shell />}>
          <Route path="/" element={<Cases />} />
          <Route path="/cases/:id" element={<p>case view</p>} />
          <Route path="/new" element={<NewMarker />} />
          <Route path="/join" element={<JoinCase />} />
        </Route>
      </Routes>
    </MemoryRouter>,
  );
}

describe("Cases", () => {
  it("single case redirects", async () => {
    mockApi([["GET", "/api/me", 200, me()], ["GET", "/api/cases", 200, [c("a1", "Sam")]]]);
    setup();
    expect(await screen.findByText("case view")).toBeTruthy();
  });

  it("shows STOP banner", async () => {
    mockApi([["GET", "/api/me", 200, me({ textsPaused: true })], ["GET", "/api/cases", 200, [c("a1", "Sam"), c("b2", "Alex")]]]);
    setup();
    expect(await screen.findByText("Texts are paused because you replied STOP. Reply START to (207) 531-5825 to resume.")).toBeTruthy();
    expect(screen.getByText("Replying STOP stops texts for all of your cases.")).toBeTruthy();
    // The case list arrives in a second fetch, after /api/me.
    expect(await screen.findByText("Sam")).toBeTruthy();
    expect(await screen.findByText("#B2")).toBeTruthy();
  });

  it("empty state without invite", async () => {
    mockApi([["GET", "/api/me", 200, me({ isOperator: true })], ["GET", "/api/cases", 200, []]]);
    setup();
    expect(await screen.findByText(/You don't have a case yet/)).toBeTruthy();
    expect(screen.getByRole("link", { name: "Invitations" })).toBeTruthy();
  });

  it("invite link goes to new case even with one case", async () => {
    mockApi([["GET", "/api/me", 200, me()], ["GET", "/api/cases", 200, [c("a1", "Sam")]]]);
    setup("/?invite=ABC");
    expect(await screen.findByText("new case ABC")).toBeTruthy();
  });

  it("invite link goes to new case even with two cases", async () => {
    mockApi([["GET", "/api/me", 200, me()], ["GET", "/api/cases", 200, [c("a1", "Sam"), c("b2", "Alex")]]]);
    setup("/?invite=ABC");
    expect(await screen.findByText("new case ABC")).toBeTruthy();
  });

  it("join form needs consent then joins", async () => {
    const f = mockApi([
      ["GET", "/api/me", 200, me()], ["GET", "/api/cases", 200, []],
      ["POST", "/api/cases/join", 200, { id: "z9" }],
    ]);
    setup();
    await userEvent.type(await screen.findByLabelText("6-digit join code"), "123456");
    const submit = screen.getByRole("button", { name: "Join case" }) as HTMLButtonElement;
    expect(submit.disabled).toBe(true);
    await userEvent.click(screen.getByLabelText(CONSENT_WEB));
    expect(submit.disabled).toBe(false);
    await userEvent.click(submit);
    expect(await screen.findByText("case view")).toBeTruthy();
    const call = f.mock.calls.find(([u]) => u === "/api/cases/join")!;
    expect(JSON.parse(call[1]!.body as string)).toEqual({ joinCode: "123456", consent: true });
  });

  it("shows an alert when cases fail to load", async () => {
    mockApi([["GET", "/api/me", 200, me()], ["GET", "/api/cases", 500, { error: "Boom" }]]);
    setup();
    expect((await screen.findByRole("alert")).textContent).toBe("Boom");
  });

  it("join link stays on the list with one case and prefills the code", async () => {
    mockApi([["GET", "/api/me", 200, me()], ["GET", "/api/cases", 200, [c("a1", "Sam")]]]);
    setup("/?join=123456");
    expect(await screen.findByText("Sam")).toBeTruthy();
    expect(screen.queryByText("case view")).toBeNull();
    expect((screen.getByLabelText("6-digit join code") as HTMLInputElement).value).toBe("123456");
    expect((screen.getByLabelText(CONSENT_WEB) as HTMLInputElement).checked).toBe(false);
  });

  it("header links to a join page that renders the join form", async () => {
    mockApi([["GET", "/api/me", 200, me()], ["GET", "/api/cases", 200, [c("a1", "Sam")]]]);
    setup("/cases/a1");
    await userEvent.click(await screen.findByRole("link", { name: "Join a case" }));
    expect(await screen.findByLabelText("6-digit join code")).toBeTruthy();
    expect(screen.getByLabelText(CONSENT_WEB)).toBeTruthy();
  });

  it("join form shows the STOP note under the consent box", async () => {
    mockApi([["GET", "/api/me", 200, me()]]);
    setup("/join?code=654321");
    expect(await screen.findByText("Replying STOP stops texts for all of your cases, because every case uses the same number.")).toBeTruthy();
    expect((screen.getByLabelText("6-digit join code") as HTMLInputElement).value).toBe("654321");
    expect(screen.getByText(CONSENT_WEB).tagName).toBe("LABEL");
  });
});
