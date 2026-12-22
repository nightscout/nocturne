<script lang="ts">
  import { page } from "$app/state";
  import type { HTMLAttributes } from "svelte/elements";
  import {
    missingTherapySettingCopy,
    type MissingTherapySettingValue,
  } from "#lib/utils/missing-therapy-setting.svelte.js";

  let {
    setting,
    ...rest
  }: {
    /** The setting the server says the forecast lacks. */
    setting: MissingTherapySettingValue;
  } & HTMLAttributes<HTMLParagraphElement> = $props();

  const copy = $derived(missingTherapySettingCopy(setting, page.data.effectivePermissions));
</script>

<p data-testid="forecast-off" {...rest}>
  Forecast off: {copy.phrase} set.
  {#if copy.fix}
    <!-- eslint-disable svelte/no-navigation-without-resolve -- copy.fix.href is resolved in missing-therapy-setting.svelte.ts -->
    <a href={copy.fix.href} class="font-medium underline underline-offset-4">{copy.fix.help}</a>
    <!-- eslint-enable svelte/no-navigation-without-resolve -->
  {/if}
</p>
