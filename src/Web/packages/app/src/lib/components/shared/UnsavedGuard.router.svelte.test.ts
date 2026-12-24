import type { Component } from "svelte";
import { beforeAll, beforeEach, describe, expect, it, vi } from "vitest";
import { page } from "vitest/browser";

type Router = typeof import("$app/navigation") & {
  start(app: object, target: HTMLElement): Promise<void>;
};

const kit = vi.hoisted(() => {
  // What Kit's build defines for its client.
  Object.assign(globalThis, {
    __SVELTEKIT_PAYLOAD__: { base: "", assets: "" },
    __SVELTEKIT_APP_DIR__: "_app",
    __SVELTEKIT_HASH_ROUTING__: false,
    __SVELTEKIT_CLIENT_ROUTING__: true,
    __SVELTEKIT_EMBEDDED__: false,
    __SVELTEKIT_DEV__: false,
    __SVELTEKIT_FORK_PRELOADS__: false,
    __SVELTEKIT_HAS_REROUTE__: false,
    __SVELTEKIT_HAS_SERVER_LOAD__: false,
    __SVELTEKIT_HAS_UNIVERSAL_LOAD__: false,
    __SVELTEKIT_APP_VERSION_CHECKS_ENABLED__: false,
    __SVELTEKIT_APP_VERSION_POLL_INTERVAL__: 0,
    __SVELTEKIT_APP_VERSION_FILE__: "version.json",
  });
  return { router: undefined as unknown as Router };
});
// Each looks the router up when it is called: Kit's client imports this module itself, so a mock
// that waited for the client would wait for ever.
vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  afterNavigate: (callback: never) => kit.router.afterNavigate(callback),
  beforeNavigate: (callback: never) => kit.router.beforeNavigate(callback),
  goto: (url: URL) => kit.router.goto(url),
}));

// @ts-expect-error -- Kit publishes no path to it
import * as client from "../../../../node_modules/@sveltejs/kit/src/runtime/client/client.js";
// @ts-expect-error -- Kit publishes no path to it
import * as state from "../../../../node_modules/@sveltejs/kit/src/runtime/app/state/client.svelte.js";
import UnsavedGuard from "./UnsavedGuard.svelte";

const HOME = "/unsaved-guard/home";
const LIST = "/unsaved-guard/list";
const EDITOR = "/unsaved-guard/editor";

const router: Router = client;
kit.router = router;

let dirty = true;
const onLeave = vi.fn();
const layout = ((anchor: unknown, props: { children: (anchor: unknown) => void }) =>
  props.children(anchor)) as unknown as Component;
const blank = (() => ({})) as unknown as Component;
const editor = ((anchor: Parameters<typeof UnsavedGuard>[0]) =>
  UnsavedGuard(anchor, {
    get dirty() {
      return dirty;
    },
    onLeave,
  })) as unknown as Component;

const question = () => page.getByRole("alertdialog");
const leave = () => question().getByRole("button", { name: "Leave" }).click({ timeout: 3000 });
const isOpen = (path: string) => vi.waitFor(() => expect(location.pathname).toBe(path));
const routerIsAt = (path: string) =>
  vi.waitFor(() => {
    expect(state.page.url.pathname).toBe(path);
    expect(state.navigating.type).toBeNull();
  });

describe("UnsavedGuard on SvelteKit's own router", () => {
  beforeAll(async () => {
    const target = document.createElement("div");
    document.body.append(target);
    document.body.style.minHeight = "5000px";
    await router.start(
      {
        nodes: [layout, blank, blank, editor].map((component) => async () => ({ component })),
        server_loads: [],
        dictionary: {
          "/unsaved-guard/editor/[id]": [3],
          "/[...page]": [2],
        },
        matchers: {},
        hooks: { handleError: ({ error }: { error: unknown }) => ({ message: String(error) }) },
      },
      target
    );
  });

  beforeEach(async () => {
    dirty = false;
    onLeave.mockClear();
    await router.goto(HOME);
    await router.goto(LIST, { state: { row: 7 } as App.PageState });
    scrollTo(0, 1200);
    await router.goto(`${EDITOR}/1`);
    dirty = true;
  });

  it("goes back to the entry itself, with its state and scroll position", async () => {
    const entries = history.length;

    history.back();
    await expect.element(question()).toBeVisible();
    await isOpen(`${EDITOR}/1`);
    await leave();

    await routerIsAt(LIST);
    expect(onLeave).toHaveBeenCalledOnce();
    expect(history.length).toBe(entries);
    expect(state.page.state).toEqual({ row: 7 });
    await vi.waitFor(() => expect(scrollY).toBe(1200));

    history.back();
    await routerIsAt(HOME);
  });

  it("goes forward again to the page that asked", async () => {
    history.back();
    await leave();
    await routerIsAt(LIST);

    history.forward();

    await routerIsAt(`${EDITOR}/1`);
  });

  it("asks again when the page is still open after the person went back", async () => {
    dirty = false;
    await router.goto(`${EDITOR}/2`);
    dirty = true;

    history.back();
    await leave();
    await routerIsAt(`${EDITOR}/1`);
    await expect.element(question()).not.toBeInTheDocument();

    history.back();
    await expect.element(question()).toBeVisible();
    await isOpen(`${EDITOR}/1`);
    await leave();
    await routerIsAt(LIST);
  });

  it("stays on the entry when the person stays", async () => {
    history.back();
    await question().getByRole("button", { name: "Stay" }).click({ timeout: 3000 });

    await expect.element(question()).not.toBeInTheDocument();
    await isOpen(`${EDITOR}/1`);
    expect(onLeave).not.toHaveBeenCalled();
    dirty = false;
  });
});
