import { describe, expect, it } from "vitest";
import { HubEvent as ApiHubEvent } from "@nocturne/api-client";
import { HubEvent } from "./constants.js";

describe("HubEvent", () => {
  it("names each event as the API does", () => {
    expect(ApiHubEvent).toMatchObject(HubEvent);
  });
});
