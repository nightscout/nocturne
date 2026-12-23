<script lang="ts">
  import { page } from "$app/state";
  import type { HTMLAttributes } from "svelte/elements";
  import type { TherapySettingGap } from "#lib/api/index.js";
  import {
    missingTherapySettingCopy,
    therapyCalculationLabel,
  } from "#lib/utils/missing-therapy-setting.svelte.js";
  import { activeProfileManager } from "#lib/utils/profile-manager.svelte.js";

  let {
    gaps,
    linked = false,
    ...rest
  }: {
    gaps: TherapySettingGap[];
    /** Links each setting to the page where it is set. Off inside something that is a link already. */
    linked?: boolean;
  } & HTMLAttributes<HTMLUListElement> = $props();

  const granted = $derived(page.data.effectivePermissions);
  const manager = $derived(
    linked
      ? activeProfileManager(
          gaps.flatMap((gap) => gap.setting ?? []),
          granted
        )
      : undefined
  );
</script>

<ul data-testid="therapy-setting-gaps" {...rest}>
  {#each gaps as gap (gap.setting)}
    {#if gap.setting}
      {@const copy = missingTherapySettingCopy(gap.setting, granted, manager)}
      <li>
        {#if linked && copy.fix}
          <!-- eslint-disable svelte/no-navigation-without-resolve -- copy.fix.href is resolved in missing-therapy-setting.svelte.ts -->
          <a href={copy.fix.href} class="font-medium text-foreground underline underline-offset-4">
            {copy.label}.
          </a>
          <!-- eslint-enable svelte/no-navigation-without-resolve -->
        {:else}
          {copy.label}.
          {#if linked}
            {copy.managed}
            {#if copy.view}
              <!-- eslint-disable svelte/no-navigation-without-resolve -- copy.view.href is resolved in missing-therapy-setting.svelte.ts -->
              <a
                href={copy.view.href}
                class="font-medium text-foreground underline underline-offset-4"
              >
                {copy.view.text}
              </a>
              <!-- eslint-enable svelte/no-navigation-without-resolve -->
            {/if}
          {/if}
        {/if}
        Not known without it: {(gap.turnsOff ?? []).map(therapyCalculationLabel).join(", ")}.
      </li>
    {/if}
  {/each}
</ul>
