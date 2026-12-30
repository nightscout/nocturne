import type { ConnectorId, UploaderId } from "@nocturne/api-client/data-sources";
import { TOKEN_APP_PARAMETER, type TokenAppId } from "@nocturne/app/constants/token-apps";

/**
 * The screens of Nocturne that the guide opens, as routes of the app. A test compares each with the
 * app's own routes.
 */
export const APP_SCREENS = [
  "/",
  "/setup",
  "/setup/alerts",
  "/setup/connect-data",
  "/setup/sharing",
  "/settings/admin",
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
  | "/settings/admin?tab=integrations"
  | `/settings/connectors/${ConnectorId}`
  | `/settings/connectors?connect=${UploaderId}`
  | `/settings/connectors?${typeof TOKEN_APP_PARAMETER}=${TokenAppId | typeof NO_APP}`;

/** In a link to the token box, an id that is no app. The box then opens without a choice. */
const NO_APP = "other";

/** The box "Create API token", with the access of an app that Nocturne knows. */
export const tokenPath = (id?: TokenAppId) =>
  `/settings/connectors?${TOKEN_APP_PARAMETER}=${id ?? NO_APP}` as const;

const isParameter = (part: string) => part.startsWith("[");

/** The route of the list that an address opens. */
export function screenAt(path: string): string | undefined {
  const [address] = path.split("?");
  const parts = address.split("/");
  const fits = (route: string) => {
    const own = route.split("/");
    return (
      own.length === parts.length &&
      own.every(
        (part, index) => part === parts[index] || (isParameter(part) && parts[index] !== "")
      )
    );
  };
  return APP_SCREENS.find((route) => route === address) ?? APP_SCREENS.find(fits);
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
        .split("/")
        .slice(0, -1)
        // A group has no part in the address.
        .filter((part) => !part.startsWith("("));
      return `/${parts.join("/")}`;
    })
  );
  return screens.filter((screen) => !routes.has(screen));
}
