<script lang="ts">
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

  const copy = $derived(missingTherapySettingCopy(setting));
</script>

<p data-testid="forecast-off" {...rest}>
  Forecast off: {copy.phrase} set.
  <!-- eslint-disable svelte/no-navigation-without-resolve -- copy.href is resolved in missing-therapy-setting.svelte.ts -->
  <a href={copy.href} class="font-medium underline underline-offset-4">{copy.help}</a>
  <!-- eslint-enable svelte/no-navigation-without-resolve -->
</p>
