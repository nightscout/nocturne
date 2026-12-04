<script lang="ts">
  import type { DirectGrantScopeOptions } from "@nocturne/api-client";
  import { distinct } from "#lib/utils/collections.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import { Separator } from "#lib/components/ui/separator/index.js";
  import {
    scopeCategories,
    type Scope,
    type ScopeCategory,
  } from "#lib/constants/scope-labels.svelte.js";
  import {
    levelsOf,
    type AccessLevel,
  } from "#lib/components/rbac/permission-categories.svelte.js";
  import { coversOf, rowState } from "./token-scope-rows.js";

  interface PermissionCategory {
    name: string;
    description?: string;
    isSubItem?: boolean;
    levels: AccessLevel[];
  }

  interface PermissionGroup {
    header: string;
    categories: PermissionCategory[];
  }

  let {
    selected = $bindable<string[]>([]),
    options,
  }: { selected: string[]; options: DirectGrantScopeOptions } = $props();

  const uid = $props.id();

  function row(
    cat: ScopeCategory,
    extra: Partial<PermissionCategory> = {}
  ): PermissionCategory {
    return {
      name: cat.label,
      description: cat.description,
      levels: levelsOf(cat),
      ...extra,
    };
  }

  const scopesOf = (cat: ScopeCategory) =>
    [cat.read, cat.readwrite, cat.full].filter((s) => s !== undefined);

  const groups = $derived.by((): PermissionGroup[] => {
    const categories = scopeCategories();
    const rowsFor = (scopes: Scope[]) =>
      scopes.flatMap((scope) =>
        categories
          .filter((cat) => scopesOf(cat).includes(scope))
          .map((cat) => row(cat))
      );
    const health = categories.filter((cat) => cat.read === "health.read");
    const healthCovers = new Set(
      health.flatMap(scopesOf).flatMap((scope) => coversOf(options, scope))
    );
    return [
      {
        header: "Health data",
        categories: [
          ...health.map((cat) => row(cat)),
          ...categories
            .filter(
              (cat) =>
                !health.includes(cat) &&
                scopesOf(cat).some((scope) => healthCovers.has(scope))
            )
            .map((cat) => row(cat, { isSubItem: true })),
        ],
      },
      {
        header: "Platform",
        categories: rowsFor([
          "connectors.read",
          "alerts.read",
          "alerts.acknowledge",
          "reports.read",
          "goals.write",
          "settings.admin",
        ]),
      },
      {
        header: "Account",
        categories: rowsFor(["identity.read", "sharing.readwrite"]),
      },
    ];
  });

  const fullAccessCategories = $derived(
    scopeCategories()
      .filter((cat) => cat.full === "*")
      .map((cat) => row(cat))
  );

  function rowName(scope: string): string | undefined {
    return scopeCategories().find((cat) =>
      scopesOf(cat).some((s) => s === scope)
    )?.label;
  }

  /** Set a new level: remove all category atoms then add the new level's atoms. */
  function setLevel(cat: PermissionCategory, newLevel: string) {
    const remove = new Set(
      distinct(cat.levels.flatMap((level) => level.atoms))
    );
    const level = cat.levels.find((l) => l.value === newLevel);
    const add = level?.atoms ?? [];
    selected = [...selected.filter((s) => !remove.has(s)), ...add];
  }
</script>

{#snippet scopeRow(cat: PermissionCategory, id: string)}
  {@const state = rowState(cat.levels, selected, options)}
  {@const parent = state.coveredBy
    .map(rowName)
    .find((name) => name !== undefined)}
  <div
    class="flex items-center justify-between gap-4 py-1.5 {cat.isSubItem
      ? 'pl-3'
      : ''}"
    class:opacity-60={state.locked}
  >
    <div class="min-w-0 flex-1">
      <div class="flex items-center gap-2">
        <span class="text-sm {!cat.isSubItem ? 'font-medium' : ''}">
          {cat.name}
        </span>
        {#if parent}
          <span class="text-xs text-muted-foreground">Covered by {parent}</span>
        {/if}
      </div>
      {#if state.refused}
        <p {id} class="text-xs text-muted-foreground leading-tight">
          You do not have this access.
        </p>
      {:else if cat.description && !state.locked}
        <p class="text-xs text-muted-foreground leading-tight">
          {cat.description}
        </p>
      {/if}
    </div>
    <Select.Root
      type="single"
      value={state.shown.value}
      onValueChange={(v) => {
        if (v) setLevel(cat, v);
      }}
      disabled={state.locked}
    >
      <Select.Trigger
        size="sm"
        class="w-40"
        aria-label={cat.name}
        aria-describedby={state.refused ? id : undefined}
      >
        {state.shown.label}
      </Select.Trigger>
      <Select.Content>
        {#each state.choices as choice (choice.level.value)}
          <Select.Item
            value={choice.level.value}
            label={choice.level.label}
            disabled={choice.block !== undefined}
          >
            <span class="flex flex-col">
              <span>{choice.level.label}</span>
              {#if choice.block === "ceiling"}
                <span class="text-xs text-muted-foreground">
                  You do not have this access.
                </span>
              {/if}
            </span>
          </Select.Item>
        {/each}
      </Select.Content>
    </Select.Root>
  </div>
{/snippet}

<div class="space-y-1">
  {#each groups as group, g (group.header)}
    <p class="text-sm font-medium pt-3 pb-1">{group.header}</p>
    {#each group.categories as cat, i (cat.name)}
      {@render scopeRow(cat, `${uid}-${g}-${i}`)}
    {/each}
  {/each}

  <Separator class="my-3" />

  {#each fullAccessCategories as cat, i (cat.name)}
    {@render scopeRow(cat, `${uid}-full-${i}`)}
  {/each}
</div>
