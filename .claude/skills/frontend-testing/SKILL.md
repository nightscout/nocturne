---
name: frontend-testing
description: "Use when writing, editing, or reviewing frontend tests in the Nocturne Web app (src/Web/packages/app). Covers vitest-browser-svelte component tests, Node unit tests, and Playwright e2e tests. Triggers on .test.ts, .svelte.test.ts, vitest, test patterns, testing questions."
---

# Frontend Testing Skill

## Unbreakable Rules

- Always use locators (`page.getBy*()`) in browser tests - never containers from `vitest-browser-svelte`
- Use `.first()`, `.nth()`, `.last()` for multiple elements to avoid strict mode violations
- Always use `untrack()` when accessing `$derived` values in tests
- Use real FormData/Request objects in server tests - minimal mocking only
- Co-locate tests with components (`.svelte.test.ts` for browser, `.test.ts` for node)
- Follow naming conventions: kebab-case files, snake_case variables
- Start tests with "Foundation First" approach using `.skip` blocks for planning
- Never click SvelteKit form submit buttons in browser tests - test state directly
- Use `await expect.element()` for all locator assertions in browser tests
- After a dialog or menu opens, wait for its focus before `fill` or a key: `renderDialog` and
  `overlayFocused` in `src/lib/test-utils/overlay-focus.ts`
- Wait for a dialog, sheet or option list to go with `await expect.element(...).not.toBeInTheDocument()`:
  its closing animation runs first, and `vi.waitFor` allows one second in all
- Never mock the API client - use remote functions as the testing boundary

## Test Architecture

```
src/Web/packages/app/
├── vitest.workspace.ts           # Loads both configs
├── vitest.config.ts              # Node environment (unit + server tests)
├── vitest.browser.config.ts      # Chromium via Playwright (component tests)
├── src/
│   ├── lib/components/
│   │   ├── my-component.svelte
│   │   ├── my-component.svelte.test.ts    # Browser component test
│   │   └── my-component.test.ts           # Node unit test (if needed)
│   └── lib/server/
│       └── auth.test.ts                   # Server-side unit test
└── e2e/
    └── demo.test.ts                       # Playwright e2e test
```

### File naming

| Test type | Suffix | Runner | When to use |
|---|---|---|---|
| Browser component | `.svelte.test.ts` | vitest-browser-svelte + Chromium | Testing rendered Svelte components |
| Node unit | `.test.ts` | vitest (Node/happy-dom) | Pure logic, server code, utilities |
| E2E | `e2e/*.test.ts` | Playwright | Full user workflows across pages (CI only) |

## Commands

Run tests through `scripts/test-gate.sh` from the repository root, and only the tests near your
change. It holds a machine-wide slot while vitest runs, since many agents share the machine, and
prints the summary and failing tests with the path of the full log. Paths may be relative to the
repository or to `src/Web/packages/app`.

```bash
scripts/test-gate.sh web src/lib/components/Foo.svelte.test.ts   # browser component tests (Chromium)
scripts/test-gate.sh web-changed                                  # browser tests related to this branch
scripts/test-gate.sh web-unit src/lib/utils/foo.test.ts           # node unit tests

# Lint after changes
cd src/Web/packages/app && pnpm lint
```

The full browser suite (`scripts/test-gate.sh full-web`) and e2e run in CI once the pull
request is ready, not on a draft. On a shared machine leave them to CI. Do not call
`pnpm test:browser` or `vitest` directly.

## Browser Component Tests (`.svelte.test.ts`)

### Basic pattern

```typescript
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect } from "vitest";
import MyComponent from "./my-component.svelte";

describe("MyComponent", () => {
  it("renders the title", async () => {
    await render(MyComponent, { props: { title: "Hello" } });

    // Always use page.getBy* locators, never container queries
    await expect.element(page.getByText("Hello")).toBeVisible();
  });

  it("handles multiple matching elements", async () => {
    await render(MyComponent, { props: { items: ["a", "b", "c"] } });

    // Use .first()/.nth()/.last() to avoid strict mode violations
    await expect.element(page.getByRole("listitem").first()).toBeVisible();
  });
});
```

### Locator priority (prefer top to bottom)

1. `page.getByRole("button", { name: "Submit" })` - accessible role + name
2. `page.getByLabel("Email")` - form inputs
3. `page.getByText("Hello")` - visible text
4. `page.getByTestId("chart")` - last resort

### Testing reactive state with `$derived`

```typescript
import { untrack } from "svelte";
import { flushSync } from "svelte";

it("updates derived value", async () => {
  const result = await render(MyComponent, { props: { count: 0 } });

  // Always use untrack() when reading $derived values in tests
  const value = untrack(() => result.component.derivedValue);
  expect(value).toBe(0);

  // After state changes, flush and re-read
  flushSync();
});
```

### What NOT to do in browser tests

```typescript
// BAD: Using container queries
const { container } = await render(MyComponent);
container.querySelector(".my-class"); // Never do this

// GOOD: Use locators
page.getByRole("button", { name: "Save" });

// BAD: Clicking form submit buttons (SvelteKit intercepts)
await page.getByRole("button", { type: "submit" }).click();

// GOOD: Test the resulting state directly
await expect.element(page.getByText("Saved")).toBeVisible();

// BAD: expect() without .element() for locators
expect(page.getByText("Hello")).toBeVisible(); // Wrong!

// GOOD: Always await expect.element()
await expect.element(page.getByText("Hello")).toBeVisible();
```

## Node Unit Tests (`.test.ts`)

### Server-side testing with real objects

```typescript
import { describe, it, expect } from "vitest";

it("parses form data correctly", async () => {
  // Use real FormData, not mocks
  const formData = new FormData();
  formData.set("email", "test@example.com");
  formData.set("name", "Test User");

  // Use real Request objects
  const request = new Request("http://localhost/api/submit", {
    method: "POST",
    body: formData,
  });

  const result = await parseSubmission(request);
  expect(result.email).toBe("test@example.com");
});
```

### What to mock, what not to mock

| Mock | Don't mock |
|---|---|
| External HTTP services | FormData, Request, Response |
| Time/dates (vi.useFakeTimers) | Zod schemas |
| Random values | URL parsing |

Never mock the Nocturne API client (`apiClient`). Tests that need API data should either:
1. Test the component with pre-resolved props (browser tests)
2. Test the remote function's transformation logic in isolation (node tests)

## Foundation First Approach

When writing a new test file, start by planning coverage with `.skip` blocks:

```typescript
describe("AlarmProfile", () => {
  it.skip("renders default alarm thresholds");
  it.skip("validates high threshold > low threshold");
  it.skip("saves profile on form submission");
  it.skip("shows error for invalid time range");
  it.skip("disables save button when form is invalid");
});
```

Then implement one test at a time, removing `.skip` as you go. This prevents scope creep and ensures comprehensive coverage before writing any test logic.

## Path Imports

Source and tests import through `package.json` subpath imports, with the file's extension:
`#lib/...` is `src/lib/...` and `#routes/...` is `src/routes/...`
(`#lib/components/ui/button/index.js`, `#lib/stores/realtime-store.svelte.js`). A `vi.mock`
specifier must match the import exactly, extension included.

## Checklist

Before finishing any testing task:

1. Tests use locators, not container queries (browser tests)
2. Multiple-element locators use `.first()` / `.nth()` / `.last()`
3. All locator assertions use `await expect.element()`
4. No mocked API client - remote functions are the boundary
5. Tests are co-located with the code they test
6. `pnpm lint` passes after changes
