import { describe, it, expect } from "vitest";
import {
  deviceKindMissingMessage,
  wholeNumberBetweenMessage,
  wholeNumberOfMinutesMessage,
} from "./ruleIssueText.svelte";

describe("alert rule messages", () => {
  it("names the range of a whole number", () => {
    expect(wholeNumberBetweenMessage(30, 250)).toBe(
      "Enter a whole number from 30 to 250."
    );
  });

  it("asks for a whole number of minutes when the range is not known", () => {
    expect(wholeNumberOfMinutesMessage()).toBe(
      "Enter a whole number of minutes."
    );
  });

  it("asks for a device kind or the channel's removal", () => {
    expect(deviceKindMissingMessage()).toBe(
      "The Device channel has no device kind selected. Choose a kind or remove the channel."
    );
  });
});
