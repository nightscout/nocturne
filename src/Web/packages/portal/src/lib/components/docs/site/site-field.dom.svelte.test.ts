import { flushSync, mount, unmount } from "svelte";
import { afterEach, expect, it } from "vitest";
import DocsSiteField from "./DocsSiteField.svelte";
import { docsSite } from "./site.svelte.js";

let field: ReturnType<typeof mount>;

afterEach(() => {
  void unmount(field);
  docsSite.clear();
});

it("calls a part of an address wrong only after the person leaves the field", () => {
  field = mount(DocsSiteField, { target: document.body });
  flushSync();
  const input = document.querySelector<HTMLInputElement>("#docs-site")!;
  const isWrong = () => input.getAttribute("aria-invalid") === "true";
  function type(value: string) {
    input.value = value;
    input.dispatchEvent(new Event("input", { bubbles: true }));
    flushSync();
  }
  function leave() {
    input.dispatchEvent(new FocusEvent("blur"));
    flushSync();
  }

  type("sam");
  expect(isWrong()).toBe(false);
  leave();
  expect(isWrong()).toBe(true);
  type("sam.example.com");
  leave();
  expect(isWrong()).toBe(false);
});

it.each([
  [
    "192.168.1.5",
    "Nocturne needs a domain name, because a passkey does not work at an IP address. Enter the domain name of your site.",
  ],
  [
    "http://sam.example.com:8080",
    "Enter the address that starts with https, because a passkey works only there.",
  ],
  [
    "sam.example.com:84433",
    "This port is not correct. Enter a number from 1 to 65535 after the colon, or enter only the domain.",
  ],
  ["sam", "Enter only the domain, for example nocturne.example.com."],
])("says why it refuses %s", (value, reason) => {
  field = mount(DocsSiteField, { target: document.body });
  flushSync();
  docsSite.set(value);
  flushSync();
  expect(document.querySelector("#docs-site")!.getAttribute("aria-invalid")).toBe("true");
  expect(document.querySelector("#docs-site-hint")!.textContent!.replace(/\s+/g, " ").trim()).toBe(
    reason
  );
});

it("takes an address with a port", () => {
  field = mount(DocsSiteField, { target: document.body });
  flushSync();
  docsSite.set("https://sam.example.com:8443/");
  flushSync();
  expect(document.querySelector("#docs-site")!.getAttribute("aria-invalid")).not.toBe("true");
  expect(docsSite.address).toBe("sam.example.com:8443");
});
