/**
 * Leaves the app for `url` with a full page load, as a sign-in or a link that the API starts with a
 * redirect to the provider needs. A module of its own, so a component test can see where a click
 * goes.
 */
export function hardNavigate(url: string): void {
  window.location.assign(url);
}
