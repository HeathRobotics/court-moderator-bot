import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { mockApi } from "../testUtils";
import { NewCase } from "./NewCase";

afterEach(() => vi.unstubAllGlobals());

describe("NewCase", () => {
  it("shows join code after create", async () => {
    const f = mockApi([["POST", "/api/cases", 201, { id: "x", shortId: "X1", joinCode: "424242" }]]);
    render(<MemoryRouter initialEntries={["/new?invite=INV1"]}><NewCase /></MemoryRouter>);
    expect((screen.getByLabelText("Invitation code") as HTMLInputElement).value).toBe("INV1");
    await userEvent.type(screen.getByLabelText("Other parent's name"), "Sam");
    await userEvent.click(screen.getByRole("button", { name: "Create case" }));
    expect(await screen.findByText(/Give this code to Sam\. They can sign up at portal\.heathrobotics\.io\/signup or text JOIN 424242 to \(207\) 531-5825\./)).toBeTruthy();
    expect(JSON.parse(f.mock.calls[0][1]!.body as string)).toEqual({ invitationCode: "INV1", otherParentName: "Sam" });
  });

  it("shows server error", async () => {
    mockApi([["POST", "/api/cases", 400, { error: "Invalid invitation code." }]]);
    render(<MemoryRouter><NewCase /></MemoryRouter>);
    await userEvent.type(screen.getByLabelText("Invitation code"), "bad");
    await userEvent.type(screen.getByLabelText("Other parent's name"), "Sam");
    await userEvent.click(screen.getByRole("button", { name: "Create case" }));
    expect((await screen.findByRole("alert")).textContent).toBe("Invalid invitation code.");
  });
});
