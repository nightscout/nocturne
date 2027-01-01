import { describe, expect, it } from "vitest";
import { sendFailureText, unaddressed } from "./unaddressed.js";

describe("unaddressed", () => {
  it.each([
    [
      "an email address",
      "Cannot send to S3cret@Mail.Example",
      { destination: "s3cret@mail.example" },
    ],
    ["a phone number without its plus", "No user 15550001111", { destination: "+15550001111" }],
    [
      "an id in the thread",
      "GET /channels/998877665544/messages failed",
      { threadId: "discord:@me:998877665544" },
    ],
    ["the whole thread", "Invalid thread telegram:-100777", { threadId: "telegram:-100777" }],
    [
      "an address beside a letter that is longer in lower case",
      "\u0130 s3cret@mail.example",
      { destination: "s3cret@mail.example" },
    ],
    ["each time it is there", "1555000 and 1555000", { destination: "1555000" }],
    ["an address that nobody gave", "Send only to s3cret@mail.example.", {}],
    ["a number that nobody gave", "No WhatsApp user +15550001111", {}],
    ["a thread that nobody gave", "Invalid thread telegram:-100777", {}],
    ["what stands before an IP address", "postgres://u:s3cret@10.0.0.5:5432/db", {}],
    ["the id of a WhatsApp message", "No message wamid.HBgLs3cret==", {}],
    ["a destination of pattern characters", "No topic a.b(c)+ here", { destination: "a.b(c)+" }],
  ])("takes out %s", (_, text, address) => {
    const shown = unaddressed(text, address);

    expect(shown).toContain("(destination)");
    expect(shown).not.toMatch(/s3cret|1555|9988|100777|a\.b/i);
  });

  it("keeps the rest, also the name of the platform", () => {
    expect(unaddressed("telegram: chat -100777 not found", { threadId: "telegram:-100777" })).toBe(
      "telegram: chat (destination) not found"
    );
    expect(unaddressed("discord is down (@me)", { threadId: "discord:@me:998877665544" })).toBe(
      "discord is down (@me)"
    );
    expect(unaddressed("rate limited (error 131026)", {})).toBe("rate limited (error 131026)");
  });
});

describe("sendFailureText", () => {
  it("names what the error wraps, and the address in none of it", () => {
    const inner = Object.assign(new Error("connect failed for s3cret@mail.example"), {
      request: { to: "s3cret@mail.example" },
    });
    const error = Object.assign(new Error("Failed to send to s3cret@mail.example"), {
      originalError: inner,
    });

    const text = sendFailureText(error, { destination: "s3cret@mail.example" });

    expect(text.reason).toBe("Failed to send to (destination)");
    expect(text.log).toContain("Failed to send to (destination)");
    expect(text.log).toContain("connect failed for (destination)");
    expect(text.log).not.toContain("s3cret");
  });
});
