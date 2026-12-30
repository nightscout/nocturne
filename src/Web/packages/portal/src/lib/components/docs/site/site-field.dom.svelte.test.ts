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
