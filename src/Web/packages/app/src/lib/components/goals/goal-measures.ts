/**
 * The goal editor's list of measures, as the report builder lists its signals: by the section and
 * group the API places each fact in, found by what the reader types with the builder's own search
 * (`searchSignals`). Consensus presets are offered first; the API gives the sets for other target
 * groups apart, and they are listed last.
 */
import type { GoalFact, GoalPreset, GoalPresetSet } from "@nocturne/api-client";
import {
  searchSignals,
  type SignalWords,
} from "#lib/components/reports/custom/workspace/signal-search.js";

/** A fact's key in the editor's lists: its dataset and field. */
export function factKey(fact: Pick<GoalFact["fact"], "dataset"> & { field: { name: string } }) {
  return `${fact.dataset}\u0000${fact.field.name}`;
}

export interface MeasureGroup {
  id: string;
  facts: GoalFact[];
}

export interface MeasureSection {
  id: string;
  groups: MeasureGroup[];
  /** How many facts the section holds. */
  count: number;
}

function rank(order: readonly string[], id: string): number {
  const at = order.indexOf(id);
  return at < 0 ? order.length : at;
}

/**
 * The facts by section and group, as the API places them. Sections and groups follow
 * `sectionOrder` and `groupOrder`, the order the report builder lists them in; one that neither
 * names comes after, and the facts keep the API's order inside a group.
 */
export function measureSections(
  facts: readonly GoalFact[],
  sectionOrder: readonly string[],
  groupOrder: readonly string[]
): MeasureSection[] {
  const sections = new Map<string, Map<string, GoalFact[]>>();
  for (const listed of facts) {
    const groups = sections.get(listed.section) ?? new Map<string, GoalFact[]>();
    sections.set(listed.section, groups);
    const group = groups.get(listed.group) ?? [];
    groups.set(listed.group, group);
    group.push(listed);
  }
  return [...sections.entries()]
    .sort(([a], [b]) => rank(sectionOrder, a) - rank(sectionOrder, b))
    .map(([id, groups]) => {
      const sorted = [...groups.entries()]
        .sort(([a], [b]) => rank(groupOrder, a) - rank(groupOrder, b))
        .map(([group, listed]) => ({ id: group, facts: listed }));
      return { id, groups: sorted, count: sorted.reduce((n, g) => n + g.facts.length, 0) };
    });
}

/** A preset the editor offers, with the fact it names. */
export interface PresetChoice {
  set: GoalPresetSet;
  preset: GoalPreset;
  listed: GoalFact;
}

/** Each set with the presets whose fact the reader was given; a set with none is left out. */
export function presetChoices(
  sets: readonly GoalPresetSet[],
  facts: readonly GoalFact[]
): { set: GoalPresetSet; choices: PresetChoice[] }[] {
  return sets
    .map((set) => ({
      set,
      choices: set.goals.flatMap((preset) => {
        const listed = facts.find(
          ({ fact }) => fact.dataset === preset.dataset && fact.field.name === preset.field
        );
        return listed ? [{ set, preset, listed }] : [];
      }),
    }))
    .filter(({ choices }) => choices.length > 0);
}

/**
 * The items that match `query`, best first, by the words `wordsOf` gives each: the report builder's
 * search, over any list.
 */
function find<T>(query: string, items: readonly T[], wordsOf: (item: T) => SignalWords): T[] {
  const keys = items.map((_, at) => String(at));
  return searchSignals(query, keys, (key) => wordsOf(items[Number(key)])).map(
    (key) => items[Number(key)]
  );
}

/** The facts that match `query`, best first, by the words `wordsOf` gives each. */
export function findMeasures(
  query: string,
  facts: readonly GoalFact[],
  wordsOf: (listed: GoalFact) => SignalWords
): GoalFact[] {
  return find(query, facts, wordsOf);
}

/** The presets that match `query`, best first, by the words of the fact each names and its set. */
export function findPresets(
  query: string,
  choices: readonly PresetChoice[],
  wordsOf: (choice: PresetChoice) => SignalWords
): PresetChoice[] {
  return find(query, choices, wordsOf);
}
