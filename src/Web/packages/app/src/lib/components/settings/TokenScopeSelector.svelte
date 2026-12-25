<script lang="ts">
  import type { DirectGrantScopeOptions } from "@nocturne/api-client";
  import { coversOf } from "#lib/authorization/scopes.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import { Separator } from "#lib/components/ui/separator/index.js";
  import {
    scopeCategories,
    type Scope,
    type ScopeCategory,
  } from "#lib/constants/scope-labels.svelte.js";
  import {
    levelsOf,
    rowState,
    scopesOf,
    withLevel,
    type AccessLevel,
  } from "#lib/components/rbac/permission-categories.svelte.js";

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

  const delegable = $derived(new Set(options.delegableScopes));
  const outside = (level: AccessLevel) => level.atoms.some((atom) => !delegable.has(atom));

  function row(cat: ScopeCategory, extra: Partial<PermissionCategory> = {}): PermissionCategory {
    return {
      name: cat.label,
      description: cat.description,
      levels: levelsOf(cat),
      ...extra,
    };
  }

  const groups = $derived.by((): PermissionGroup[] => {
    const categories = scopeCategories();
    const rowsFor = (scopes: Scope[]) =>
      scopes.flatMap((scope) =>
        categories.filter((cat) => scopesOf(cat).includes(scope)).map((cat) => row(cat))
      );
    const health = categories.filter((cat) => cat.read === "health.read");
    const healthCovers = new Set(health.flatMap(scopesOf).flatMap(coversOf));
    return [
      {
        header: "Health data",
        categories: [
          ...health.map((cat) => row(cat)),
          ...categories
            .filter(
              (cat) =>
                !health.includes(cat) && scopesOf(cat).some((scope) => healthCovers.has(scope))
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

</script>

{#snippet scopeRow(cat: PermissionCategory, id: string)}
  {@const state = rowState(cat.levels, selected, outside)}
  {@const refused = cat.levels.slice(1).every(outside)}
  {@const locked = state.choices.every((c) => c.level === state.shown || c.block !== undefined)}
  <div
    class="flex items-center justify-between gap-4 py-1.5 {cat.isSubItem ? 'pl-3' : ''}"
    class:opacity-60={locked}
  >
    <div class="min-w-0 flex-1">
      <div class="flex items-center gap-2">
        <span class="text-sm {!cat.isSubItem ? 'font-medium' : ''}">
          {cat.name}
        </span>
        {#if state.coveredBy}
          <span class="text-xs text-muted-foreground">Covered by {state.coveredBy}</span>
        {/if}
      </div>
      {#if refused}
        <p {id} class="text-xs text-muted-foreground leading-tight">You do not have this access.</p>
      {:else if cat.description && !locked}
        <p class="text-xs text-muted-foreground leading-tight">
          {cat.description}
        </p>
      {/if}
    </div>
    <Select.Root
      type="single"
      value={state.shown.value}
      onValueChange={(v) => {
        if (v) selected = withLevel(cat.levels, selected, v);
      }}
      disabled={locked}
    >
      <Select.Trigger
        size="sm"
        class="w-40"
        aria-label={cat.name}
        aria-describedby={refused ? id : undefined}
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
              {#if choice.block === "refused"}
                <span class="text-xs text-muted-foreground">You do not have this access.</span>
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
