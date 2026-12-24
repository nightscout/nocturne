import { execFileSync } from "node:child_process";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";

const entrypoint = fileURLToPath(new URL("../../../entrypoint.sh", import.meta.url));

/** The database URI the web server starts with, given only `env`. */
const uri = (env: Record<string, string>): string =>
  execFileSync("/bin/sh", [entrypoint, "/bin/sh", "-c", 'printf %s "$NOCTURNE_POSTGRES_URI"'], {
    env: { PATH: process.env.PATH ?? "", ...env },
    encoding: "utf8",
  });

const PIECES = {
  WEB_DB_HOST: "db",
  WEB_DB_PORT: "5432",
  WEB_DB_NAME: "nocturne",
  WEB_DB_PASSWORD: "pw",
};

describe("entrypoint.sh", () => {
  it("builds the URI from the pieces, with the role the chart names", () => {
    expect(uri({ ...PIECES, WEB_DB_USER: "nocturne-web" })).toBe(
      "postgresql://nocturne-web:pw@db:5432/nocturne"
    );
  });

  it("uses the default role for a chart that names none", () => {
    expect(uri(PIECES)).toBe("postgresql://nocturne_web:pw@db:5432/nocturne");
  });

  it("keeps a URI that is set, with or without the pieces", () => {
    const own = "postgresql://own:pw@elsewhere/bot";
    expect(uri({ ...PIECES, NOCTURNE_POSTGRES_URI: own })).toBe(own);
    expect(uri({ NOCTURNE_POSTGRES_URI: own })).toBe(own);
  });

  it("sets none when there is neither", () => {
    expect(uri({})).toBe("");
  });
});
