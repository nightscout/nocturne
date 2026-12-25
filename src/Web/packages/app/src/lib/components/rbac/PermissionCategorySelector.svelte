<script lang="ts">
  import { satisfiesAllScopes } from "#lib/authorization/scopes.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import {
    permissionGroups,
    rowState,
    withLevel,
    type AccessLevel,
    type PermissionCategory,
    type RowState,
  } from "./permission-categories.svelte";

  let {
    selected = $bindable<string[]>([]),
    readonly = false,
    grantedByRoles = [],
    refusedAtoms = [],
    lockedAtoms = [],
  }: {
    selected: string[];
    readonly?: boolean;
    grantedByRoles?: string[];
    /** A level holding any of these atoms cannot be chosen. */
    refusedAtoms?: string[];
    /** A level that would add or remove any of these atoms cannot be chosen. */
    lockedAtoms?: string[];
  } = $props();

  const groups = $derived(permissionGroups());

  interface Row {
    cat: PermissionCategory;
    state: RowState;
    /** The member's roles give the shown level already. */
    roleGranted: boolean;
    /** The row can be changed, but a lock keeps a level of it from being chosen. */
    showsLock: boolean;
  }

  function changesLocked(cat: PermissionCategory, level: AccessLevel): boolean {
    return cat.levels
      .flatMap((l) => l.atoms)
      .some((a) => lockedAtoms.includes(a) && selected.includes(a) !== level.atoms.includes(a));
  }

  function rowOf(cat: PermissionCategory): Row {
    const state = rowState(
      cat.levels,
      selected,
      (level) => level.atoms.some((a) => refusedAtoms.includes(a)) || changesLocked(cat, level)
    );
    const { atoms } = state.shown;
    const roleGranted = atoms.length > 0 && satisfiesAllScopes(grantedByRoles, atoms);
    return {
      cat,
      state,
      roleGranted,
      showsLock:
        !readonly &&
        !roleGranted &&
        !state.coveredInFull &&
        cat.levels.some((level) => changesLocked(cat, level)),
    };
  }

  const rows = $derived(
    groups.map((group) => ({ header: group.header, rows: group.categories.map(rowOf) }))
  );
  const lockShown = $derived(rows.some((group) => group.rows.some((row) => row.showsLock)));

  const id = $props.id();
  const lockReasonId = `${id}-lock`;
</script>

<div class="space-y-1">
  {#if lockShown}
    <p id={lockReasonId} class="text-xs text-muted-foreground">
      You cannot change a permission that you cannot give.
    </p>
  {/if}
  {#each rows as group (group.header)}
    <p class="text-sm font-medium pt-3 pb-1">{group.header}</p>
    {#each group.rows as { cat, state, roleGranted, showsLock } (cat.name)}
      {@const locked = roleGranted || state.coveredInFull}
      <div
        class="flex items-center justify-between gap-4 py-1.5 {cat.isSubItem ? 'pl-3' : ''}"
        class:opacity-60={locked}
      >
        <div class="min-w-0 flex-1">
          <div class="flex items-center gap-2">
            <span class="text-sm">{cat.name}</span>
            {#if roleGranted}
              <span class="text-xs text-muted-foreground">Granted by role</span>
            {:else if state.coveredBy}
              <span class="text-xs text-muted-foreground">Covered by {state.coveredBy}</span>
            {/if}
          </div>
          {#if !locked}
            <p class="text-xs text-muted-foreground leading-tight">{cat.description}</p>
          {/if}
        </div>
        <Select.Root
          type="single"
          value={state.shown.value}
          onValueChange={(v) => {
            if (v) selected = withLevel(cat.levels, selected, v);
          }}
          disabled={readonly || locked}
        >
          <Select.Trigger
            size="sm"
            class="w-40"
            aria-describedby={showsLock ? lockReasonId : undefined}
          >
            {state.shown.label}
          </Select.Trigger>
          <Select.Content>
            {#each state.choices as { level, block } (level.value)}
              <Select.Item
                value={level.value}
                label={level.label}
                disabled={block !== undefined}
              />
            {/each}
          </Select.Content>
        </Select.Root>
      </div>
    {/each}
  {/each}
</div>
