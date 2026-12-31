import {
  KNOWN_OAUTH_CLIENTS,
  type KnownOAuthClient,
} from "@nocturne/api-client/known-oauth-clients";
import { scopeCategories, type ScopeCategory } from "@nocturne/app/constants/scope-labels.svelte";
import { levelsOf } from "@nocturne/app/components/rbac/permission-categories.svelte.ts";
import { KNOWN_CLIENT_REASONS } from "./known-client-reasons";

export interface KnownClientRow {
  permission: string;
  level: string;
  reason: string;
}

export interface KnownClientTable {
  name: string;
  rows: KnownClientRow[];
}

export interface ReasonPart {
  text: string;
  code: boolean;
}

/** A sentence split at its backticks: the odd parts are code. */
export function reasonParts(reason: string): ReasonPart[] {
  return reason.split("`").map((text, i) => ({ text, code: i % 2 === 1 }));
}

/** The scope that names a dialog row: its read scope, or its only one. */
export function rowId(category: ScopeCategory): string | undefined {
  return category.read ?? category.full;
}

/** The rows of the API key dialog that a set of scopes fills, in dialog order, with their level. */
export function permissionRows(
  scopes: readonly string[],
  categories: readonly ScopeCategory[] = scopeCategories()
): { id: string; permission: string; level: string }[] {
  const held = new Set(scopes);
  return categories.flatMap((category) => {
    const id = rowId(category);
    const scopeOf: Record<string, string | undefined> = {
      read: category.read,
      readwrite: category.readwrite,
      full: category.full,
    };
    const level = levelsOf(category).findLast((l) => held.has(scopeOf[l.value] ?? ""));
    return id && level ? [{ id, permission: category.label, level: level.label }] : [];
  });
}

/**
 * The rows of the API key dialog that a known client's typical scopes fill, in dialog order, each
 * with the sentence that says what the client does with it. Sentences are keyed by {@link rowId},
 * never by the translated row name. A scope with no dialog row, a row with no sentence and a
 * sentence with no row all throw, so the page cannot disagree with the client.
 */
export function knownClientTable(
  softwareId: string,
  reasons: Readonly<Record<string, string>> = KNOWN_CLIENT_REASONS[softwareId] ?? {},
  clients: readonly KnownOAuthClient[] = KNOWN_OAUTH_CLIENTS,
  categories: readonly ScopeCategory[] = scopeCategories()
): KnownClientTable {
  const client = clients.find((c) => c.softwareId === softwareId);
  if (!client) throw new Error(`No known OAuth client has the software id ${softwareId}`);

  const rows = permissionRows(client.typicalScopes, categories);

  const covered = new Set<string | undefined>(
    categories.flatMap((c) => [c.read, c.readwrite, c.full])
  );
  const orphan = client.typicalScopes.find((scope) => !covered.has(scope));
  if (orphan)
    throw new Error(`${client.displayName} holds ${orphan}, which no API key dialog row sets`);

  const missing = rows.find((row) => !Object.hasOwn(reasons, row.id));
  if (missing)
    throw new Error(`${client.displayName} has the row ${missing.id}, which has no sentence`);
  const extra = Object.keys(reasons).find((id) => !rows.some((row) => row.id === id));
  if (extra)
    throw new Error(
      `${client.displayName} has a sentence for ${extra}, which none of its scopes set`
    );

  return {
    name: client.displayName,
    rows: rows.map(({ id, permission, level }) => ({ permission, level, reason: reasons[id] })),
  };
}
