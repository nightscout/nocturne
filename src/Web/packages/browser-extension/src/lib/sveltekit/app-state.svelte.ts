import { SvelteURL } from "svelte/reactivity";

/**
 * `$app/state` for the app components the extension renders. They read the viewer's granted
 * scopes from `page.data.effectivePermissions`, which the popup fills from
 * `GET /api/v4/me/permissions`.
 */
interface PageData {
  effectivePermissions: string[];
  [key: string]: unknown;
}

const data: PageData = { effectivePermissions: [] };
const params: Record<string, string> = {};
const route: { id: string | null } = { id: null };

export const page = $state({
  url: new SvelteURL(globalThis.location?.href ?? "chrome-extension://nocturne/"),
  params,
  route,
  status: 200,
  error: null,
  data,
  form: null,
  state: {},
});

export const navigating = { current: null };

export const updated = { current: false, check: () => Promise.resolve(false) };
