import { execFileSync } from "node:child_process";
import { createRequire } from "node:module";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";

const entrypoint = fileURLToPath(new URL("../../../entrypoint.sh", import.meta.url));

/** The database URI the web server starts with, given only `env`. */
const uri = (env: Record<string, string>): string =>
  execFileSync("/bin/sh", [entrypoint, "/bin/sh", "-c", 'printf %s "$NOCTURNE_POSTGRES_URI"'], {
    env: { PATH: process.env.PATH ?? "", ...env },
    encoding: "utf8",
  });

interface Connection {
  password: string;
  host: string;
  port: number;
  database: string;
}

/** `connectionString` as the bot's PostgreSQL client reads it. */
function parse(connectionString: string): Connection {
  const bot = createRequire(import.meta.url).resolve("@nocturne/bot/package.json");
  const { Client } = createRequire(bot)("pg") as {
    Client: new (options: { connectionString: string }) => { connectionParameters: Connection };
  };
  return new Client({ connectionString }).connectionParameters;
}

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

  it.each(["a/b?c#d@e:f", "a%20b", "a;b'c\"d\\ $HOME `x` $(y)", "\u00e9", "two\nlines"])(
    "encodes a password so that the client reads it back: %j",
    (password) => {
      const read = parse(uri({ ...PIECES, WEB_DB_PASSWORD: password }));
      expect(read).toMatchObject({ password, host: "db", port: 5432, database: "nocturne" });
    }
  );

  it("leaves out newlines at the end of a password", () => {
    expect(parse(uri({ ...PIECES, WEB_DB_PASSWORD: "pw\n" })).password).toBe("pw");
  });

  it.each(["a@b+c", "my;db$1", "a/b", "a%20b c", "\u00e9"])(
    "encodes a database name so that the client reads it back: %j",
    (database) => {
      expect(parse(uri({ ...PIECES, WEB_DB_NAME: database })).database).toBe(database);
    }
  );

  it.each(["a?b", "a#b"])("refuses the database name %j, which the client cannot read", (name) => {
    expect(() => uri({ ...PIECES, WEB_DB_NAME: name })).toThrow();
  });

  it("puts an IPv6 host in brackets once", () => {
    for (const host of ["fd00::1", "[fd00::1]"]) {
      expect(new URL(uri({ ...PIECES, WEB_DB_HOST: host })).hostname).toBe("[fd00::1]");
    }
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
