/** `$app/env` for the app components the extension renders: always the browser, never the server. */
export const browser = true;
export const building = false;
export const dev = import.meta.env.DEV;
export const version = "browser-extension";
