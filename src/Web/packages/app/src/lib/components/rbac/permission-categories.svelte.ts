import { coversOf } from "#lib/authorization/scopes.js";
import { distinct } from "#lib/utils/collections.js";
import {
  scopeCategories,
  type Scope,
  type ScopeCategory,
  type ScopeCategoryGroup,
} from "#lib/constants/scope-labels.svelte.js";

export interface AccessLevel {
  value: string;
  label: string;
  atoms: string[];
}

export interface PermissionCategory {
  name: string;
  description: string;
  isSubItem: boolean;
  levels: AccessLevel[];
}

export interface PermissionGroup {
  header: string;
  categories: PermissionCategory[];
}

/** The levels of a row, no access first and each one above the last. */
export function levelsOf(cat: ScopeCategory): AccessLevel[] {
  const none: AccessLevel = { value: "none", label: "No access", atoms: [] };
  if (cat.full) {
    return [none, { value: "full", label: "Full access", atoms: [cat.full] }];
  }
  const read = cat.read ? [cat.read] : [];
  const levels = [none, { value: "read", label: "Read", atoms: read }];
  if (cat.readwrite) {
    levels.push({ value: "readwrite", label: "Read & write", atoms: [...read, cat.readwrite] });
  }
  return levels;
}

/** The scopes that a row is about. */
export function scopesOf(cat: ScopeCategory): Scope[] {
  return [cat.read, cat.readwrite, cat.full].filter((scope) => scope !== undefined);
}

/** The name of the row that sets `scope`. */
function rowName(scope: string): string | undefined {
  return scopeCategories().find((cat) => scopesOf(cat).some((s) => s === scope))?.label;
}

/** Why a level cannot be picked: another row already gives more, or the row's caller refuses it. */
export type LevelBlock = "parent" | "refused";

export interface LevelChoice {
  level: AccessLevel;
  block?: LevelBlock;
}

export interface RowState {
  shown: AccessLevel;
  choices: LevelChoice[];
  /** The name of the first other row that gives this row a level above none. */
  coveredBy?: string;
  /** Another row already gives the highest level. */
  coveredInFull: boolean;
}

function highestHeld(levels: AccessLevel[], held: ReadonlySet<string>): number {
  return levels.findLastIndex((level) => level.atoms.every((atom) => held.has(atom)));
}

/**
 * One row of a permission picker or summary. The shown level is the highest one that the selected
 * scopes give, with what each selected scope covers. Levels below what other rows already give
 * cannot be picked, and neither can a level that `refuses` names.
 */
export function rowState(
  levels: AccessLevel[],
  selected: readonly string[],
  refuses: (level: AccessLevel) => boolean = () => false
): RowState {
  const own = new Set(levels.flatMap((level) => level.atoms));
  const parents = selected.filter((scope) => !own.has(scope));

  const floor = highestHeld(levels, new Set(parents.flatMap(coversOf)));
  const shown = highestHeld(levels, new Set([...selected, ...selected.flatMap(coversOf)]));

  return {
    shown: levels[shown],
    choices: levels.map((level, i) => {
      if (i < floor) return { level, block: "parent" };
      return refuses(level) ? { level, block: "refused" } : { level };
    }),
    coveredBy: parents
      .filter((scope) => coversOf(scope).some((atom) => levels[floor].atoms.includes(atom)))
      .map(rowName)
      .find((name) => name !== undefined),
    coveredInFull: floor === levels.length - 1,
  };
}

/** `selected` with a row set to the level `value`, and every other row as it was. */
export function withLevel(
  levels: AccessLevel[],
  selected: readonly string[],
  value: string
): string[] {
  const own = new Set(levels.flatMap((level) => level.atoms));
  const atoms = levels.find((level) => level.value === value)?.atoms ?? [];
  return distinct([...selected.filter((scope) => !own.has(scope)), ...atoms]);
}

function groupHeaders(): [ScopeCategoryGroup, string][] {
  return [
    ["record", "Patient record"],
    ["therapy", "Therapy settings"],
    ["account", "Account"],
    ["administration", "Administration"],
    ["audit", "Audit"],
  ];
}

export function permissionGroups(): PermissionGroup[] {
  const categories = scopeCategories();
  return groupHeaders().map(([group, header]) => ({
    header,
    categories: categories
      .filter((cat) => cat.group === group)
      .map((cat) => ({
        name: cat.label,
        description: cat.description,
        isSubItem: group === "administration" || group === "audit",
        levels: levelsOf(cat),
      })),
  }));
}
