import { render, screen, within } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import { MessageList, PortalMessage } from "./MessageList";

const base: PortalMessage = { id: "1", direction: "sent", at: "2026-12-01T15:30:00Z", text: "hi", deliveredText: null, aiVersion: false, status: "Delivered" };

describe("MessageList", () => {
  it("sent message shows status and AI label", () => {
    render(<MessageList otherName="Sam" messages={[{ ...base, text: "you jerk", deliveredText: "Please be kinder", aiVersion: true }]} />);
    const item = screen.getByRole("listitem", { name: "You" });
    expect(within(item).getByText("you jerk")).toBeTruthy();
    expect(within(item).getByText("Sent as:")).toBeTruthy();
    expect(within(item).getByText("Please be kinder")).toBeTruthy();
    expect(within(item).getByText("AI-suggested version sent")).toBeTruthy();
    expect(within(item).getByText("Delivered")).toBeTruthy();
  });

  it("received message shows no status label beyond delivery", () => {
    render(<MessageList otherName="Sam" messages={[{ ...base, id: "2", direction: "received", text: "see you at 5", status: "Delivered" }]} />);
    const item = screen.getByRole("listitem", { name: "Sam" });
    expect(within(item).getByText("Delivered")).toBeTruthy();
    expect(within(item).queryByText("Sent as:")).toBeNull();
    expect(within(item).queryByText("AI-suggested version sent")).toBeNull();
  });

  it("shows empty state", () => {
    render(<MessageList otherName="Sam" messages={[]} />);
    expect(screen.getByText("No messages yet.")).toBeTruthy();
  });
});
