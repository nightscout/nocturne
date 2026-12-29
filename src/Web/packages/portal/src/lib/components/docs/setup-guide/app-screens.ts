import type { ConnectorId, UploaderId } from "@nocturne/api-client/data-sources";

/**
 * The screens of Nocturne that the guide opens, as routes of the app. A test compares each with the
 * app's own routes.
 */
export const APP_SCREENS = [
  "/",
  "/setup/alerts",
  "/setup/connect-data",
  "/setup/sharing",
  "/settings/connectors",
  "/settings/connectors/[connector]",
  "/settings/connectors/google-health",
  "/settings/integrations/chat",
  "/settings/members",
  "/settings/migration",
  "/alerts",
  "/clock",
  "/reports/treatments",
] as const;

/** An address on the person's own site. */
export type AppPath =
  | Exclude<(typeof APP_SCREENS)[number], `${string}[${string}`>
  | `/settings/connectors/${ConnectorId}`
  | `/settings/connectors?connect=${UploaderId}`;

const pattern = (route: string) =>
  route.replace(/[.*+?^${}()|\\]/g, "\\$&").replace(/\[[^\]]+\]/g, "[^/]+");

/** The route of the list that an address opens. */
export function screenAt(path: string): string | undefined {
  const [address] = path.split("?");
  return (
    APP_SCREENS.find((route) => route === address) ??
    APP_SCREENS.find((route) => new RegExp(`^${pattern(route)}$`).test(address))
  );
}

/** The screens of the list that the app no longer has. `pages` are its page files. */
export function missingScreens(
  pages: readonly string[],
  screens: readonly string[] = APP_SCREENS
): string[] {
  const routes = new Set(
    pages.map((page) => {
      const parts = page
        .replaceAll("\\", "/")
        .replace(/(?:^|\/)\+page(?:@[^/]*)?\.svelte$/, "")
        .split("/")
        // A group has no part in the address.
        .filter((part) => part !== "" && !/^\(.+\)$/.test(part));
      return `/${parts.join("/")}`;
    })
  );
  return screens.filter((screen) => !routes.has(screen));
}
