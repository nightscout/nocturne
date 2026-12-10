import type { DirectGrantScopeOptions } from "@nocturne/api-client";
import type { AccessLevel } from "#lib/components/rbac/permission-categories.svelte.js";

/**
 * Why a level cannot be picked: another row already gives more, or the caller
 * does not hold it.
 */
export type LevelBlock = "parent" | "ceiling";

export interface LevelChoice {
  level: AccessLevel;
  block?: LevelBlock;
}

export interface RowState {
  shown: AccessLevel;
  choices: LevelChoice[];
  /** Selected scopes of other rows that give this row a level above none. */
  coveredBy: string[];
  /** Every level above none is outside the caller's access. */
  refused: boolean;
  /** No level other than the shown one can be picked. */
  locked: boolean;
}

export function coversOf(
  options: DirectGrantScopeOptions,
  scope: string
): string[] {
  return options.coverage?.find((c) => c.scope === scope)?.covers ?? [];
}

function highestHeld(levels: AccessLevel[], held: Set<string>): number {
  for (let i = levels.length - 1; i > 0; i--) {
    if (levels[i].atoms.every((a) => held.has(a))) return i;
  }
  return 0;
}

/**
 * One row of the token picker. `levels` starts with the no-access level, as
 * `levelsOf` builds it. The shown level is the highest one that the selected
 * scopes give, with what each selected scope covers. Levels below what other
 * rows already give cannot be picked, and neither can a level with a scope
 * outside the caller's delegable scopes.
 */
export function rowState(
  levels: AccessLevel[],
  selected: readonly string[],
  options: DirectGrantScopeOptions
): RowState {
  const own = new Set(levels.flatMap((l) => l.atoms));
  const delegable = new Set(options.delegableScopes);
  const parents = selected.filter((s) => !own.has(s));

  const fromParents = new Set(parents.flatMap((p) => coversOf(options, p)));
  const floor = highestHeld(levels, fromParents);
  const held = new Set([
    ...selected,
    ...selected.flatMap((s) => coversOf(options, s)),
  ]);
  const shown = highestHeld(levels, held);

  const outside = (level: AccessLevel) =>
    level.atoms.some((a) => !delegable.has(a));
  const choices = levels.map((level, i): LevelChoice => {
    if (i < floor) return { level, block: "parent" };
    return outside(level) ? { level, block: "ceiling" } : { level };
  });

  return {
    shown: levels[shown],
    choices,
    coveredBy: parents.filter((p) =>
      coversOf(options, p).some((a) => levels[floor].atoms.includes(a))
    ),
    refused: levels.slice(1).every(outside),
    locked: choices.every((c, i) => i === shown || c.block !== undefined),
  };
}
