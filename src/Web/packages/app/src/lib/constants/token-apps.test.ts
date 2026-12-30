import { KNOWN_OAUTH_CLIENTS } from "@nocturne/api-client/known-oauth-clients";
import { CREDENTIAL_QUERY_PARAMETERS } from "@nocturne/api-client/credential-routes";
import { describe, expect, it } from "vitest";
import { scopesOf } from "#lib/components/rbac/permission-categories.svelte.js";
import { scopeCategories } from "./scope-labels.svelte.js";
import { isTokenAppId, TOKEN_APP_PARAMETER, TOKEN_APPS, VIEWER_SCOPES } from "./token-apps.js";
import type { TokenApp } from "./token-apps.js";

const apps: [string, TokenApp][] = Object.entries(TOKEN_APPS);

describe("the access of a token for an app", () => {
  it("can change nothing", () => {
    expect(apps.flatMap(([, { scopes }]) => scopes)).toSatisfyAll((scope: string) =>
      scope.endsWith(".read")
    );
    expect(VIEWER_SCOPES).toEqual(["glucose.read"]);
  });

  it("has a row of its own in the box", () => {
    const rows: string[] = scopeCategories().flatMap(scopesOf);
    for (const [id, { scopes }] of apps)
      expect(rows, id).toEqual(expect.arrayContaining([...scopes]));
  });

  it("is confirmed for these apps", () => {
    const confirmed = apps.filter(([, app]) => app.confirmed).map(([id]) => id);
    expect(confirmed).toEqual(["sugarpixel", "loopfollow"]);
    expect(TOKEN_APPS.sugarpixel.scopes).toEqual(VIEWER_SCOPES);
  });

  it("is glucose only where nobody could confirm what the app reads", () => {
    for (const [id, { scopes, confirmed }] of apps) {
      if (!confirmed) expect(scopes, id).toEqual(VIEWER_SCOPES);
    }
  });

  it("is no more than the same app asks for when it signs in by itself", () => {
    const known = apps.flatMap(([, { label, scopes }]) => {
      const client = KNOWN_OAUTH_CLIENTS.find(({ displayName }) => displayName === label);
      return client ? [{ label, scopes, typical: client.typicalScopes }] : [];
    });
    expect(known.map(({ label }) => label)).toEqual(["Sugarmate", "Nightwatch"]);
    for (const { label, scopes, typical } of known) {
      expect(typical, label).toEqual(expect.arrayContaining([...scopes]));
    }
  });
});

it("knows an app by its id only", () => {
  expect(isTokenAppId("sugarmate")).toBe(true);
  for (const id of ["", "Sugarmate", "toString", "__proto__", "*"])
    expect(isTokenAppId(id)).toBe(false);
});

it("has a parameter that no log takes for a credential, since the link must stay whole", () => {
  expect(CREDENTIAL_QUERY_PARAMETERS).not.toContain(TOKEN_APP_PARAMETER);
});
