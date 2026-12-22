<script lang="ts">
  import { page } from "$app/state";
  import type { HTMLAttributes } from "svelte/elements";
  import {
    missingTherapySettingCopy,
    type MissingTherapySettingValue,
  } from "#lib/utils/missing-therapy-setting.svelte.js";
  import { activeProfileManager } from "#lib/utils/profile-manager.svelte.js";

  let {
    setting,
    ...rest
  }: {
    /** The setting the server says the forecast lacks. */
    setting: MissingTherapySettingValue;
  } & HTMLAttributes<HTMLParagraphElement> = $props();

  const granted = $derived(page.data.effectivePermissions);
  const copy = $derived(
    missingTherapySettingCopy(setting, granted, activeProfileManager([setting], granted))
  );
</script>

<p data-testid="forecast-off" {...rest}>
  {copy.forecastOff}
  {#if copy.fix}
    <!-- eslint-disable svelte/no-navigation-without-resolve -- copy.fix.href is resolved in missing-therapy-setting.svelte.ts -->
    <a href={copy.fix.href} class="font-medium underline underline-offset-4">{copy.fix.help}</a>
    <!-- eslint-enable svelte/no-navigation-without-resolve -->
  {:else}
    {copy.managed}
    {#if copy.view}
      <!-- eslint-disable svelte/no-navigation-without-resolve -- copy.view.href is resolved in missing-therapy-setting.svelte.ts -->
      <a href={copy.view.href} class="font-medium underline underline-offset-4">{copy.view.text}</a>
      <!-- eslint-enable svelte/no-navigation-without-resolve -->
    {/if}
  {/if}
</p>
