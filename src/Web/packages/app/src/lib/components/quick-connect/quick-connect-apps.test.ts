import { describe, expect, it } from "vitest";
import { PRELUDE, XDRIP, appDeepLink, connectPageUrl } from "./quick-connect-apps.svelte";

describe("the links of a quick-connect app", () => {
  it.each([
    [XDRIP, "xdrip://connect/nocturne?url=https%3A%2F%2Fdemo.example", "/connect/xdrip"],
    [PRELUDE, "prelude://connect?url=https%3A%2F%2Fdemo.example", "/connect/prelude"],
  ])("are the addresses the released $name app knows", (app, deepLink, path) => {
    for (const instance of ["https://demo.example", "https://demo.example//"]) {
      expect(appDeepLink(app, instance)).toBe(deepLink);
      expect(connectPageUrl(app, instance)).toBe(`https://demo.example${path}`);
    }
  });

  it("download each app from its own project", () => {
    expect(XDRIP.downloadUrl).toBe("https://github.com/NightscoutFoundation/xDrip/releases");
    expect(PRELUDE.downloadUrl).toBe("https://github.com/nightscout/prelude/releases");
  });
});
