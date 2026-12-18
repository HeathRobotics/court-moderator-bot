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

  it("shows auto answer for sent and received", () => {
    render(<MessageList otherName="Sam" messages={[
      { ...base, id: "3", text: "What time Thursday?", status: "Answered automatically", autoAnswer: "Sam works 4:30 to 10." },
      { ...base, id: "4", direction: "received", text: "Did you pay?", status: "Answered automatically", autoAnswer: "You said you paid." },
    ]} />);
    const sent = screen.getByRole("listitem", { name: "You" });
    expect(within(sent).getByText("What time Thursday?")).toBeTruthy();
    expect(within(sent).getByText("Answered automatically:")).toBeTruthy();
    expect(within(sent).getByText("Sam works 4:30 to 10.")).toBeTruthy();
    expect(within(sent).getByText("Answered automatically", { selector: ".status" })).toBeTruthy();
    const received = screen.getByRole("listitem", { name: "Sam" });
    expect(within(received).getByText("Sam asked:")).toBeTruthy();
    expect(within(received).getByText("Did you pay?")).toBeTruthy();
    expect(within(received).getByText("You said you paid.")).toBeTruthy();
  });

  it("shows where an auto answer came from for both parents", () => {
    render(<MessageList otherName="Sam" messages={[
      { ...base, id: "5", text: "What time Thursday?", status: "Answered automatically", autoAnswer: "Sam works 4:30 to 10.",
        autoAnswerSource: "(from Sam's message on Dec 10)" },
      { ...base, id: "6", direction: "received", text: "Did you pay?", status: "Answered automatically", autoAnswer: "Alex said they paid.",
        autoAnswerSource: "(from Alex's message on Dec 12)" },
    ]} />);
    expect(within(screen.getByRole("listitem", { name: "You" })).getByText("(from Sam's message on Dec 10)")).toBeTruthy();
    expect(within(screen.getByRole("listitem", { name: "Sam" })).getByText("(from Alex's message on Dec 12)")).toBeTruthy();
  });

  it("shows empty state", () => {
    render(<MessageList otherName="Sam" messages={[]} />);
    expect(screen.getByText("No messages yet.")).toBeTruthy();
  });
});
