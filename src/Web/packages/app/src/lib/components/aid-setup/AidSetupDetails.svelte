<script lang="ts">
  /** Everything AAPS sent of one setup. */
  import { AidConfigurationPart, type AidConfigurationDto } from "#lib/api/index.js";
  import {
    aidPartLabel,
    aidSettingLabel,
    aidSettings,
    aidValueText,
  } from "./aid-setup-labels.svelte.js";

  let { configuration }: { configuration: AidConfigurationDto } = $props();

  const rows = $derived.by(() => {
    const sent: Record<string, unknown> = configuration.settings ?? {};
    const parts = [
      { part: AidConfigurationPart.Aps, value: configuration.aps },
      { part: AidConfigurationPart.Sensitivity, value: configuration.sensitivity },
      { part: AidConfigurationPart.Insulin, value: configuration.insulin },
      { part: AidConfigurationPart.Smoothing, value: configuration.smoothing },
    ];
    const names = [...new Set([...Object.keys(aidSettings()), ...Object.keys(sent)])];
    return [
      ...parts
        .filter(({ value }) => value != null)
        .map(({ part, value }) => ({
          key: String(part),
          label: aidPartLabel(part),
          text: aidValueText(value),
        })),
      ...names
        .filter((name) => sent[name] != null)
        .map((name) => ({
          key: `setting-${name}`,
          label: aidSettingLabel(name),
          text: aidValueText(sent[name], name),
        })),
    ];
  });
</script>

{#if configuration.settings?.simple_mode === true}
  <p class="mt-1 text-xs text-muted-foreground">
    In simple mode, AAPS uses its own default for many of these settings. The values here can be
    different from the values that AAPS uses.
  </p>
{/if}
<dl class="mt-1 text-sm">
  {#each rows as row (row.key)}
    <div class="flex justify-between gap-3 border-b border-border/60 py-1 tabular-nums">
      <dt>{row.label}</dt>
      <dd class="m-0 text-right">{row.text}</dd>
    </div>
  {/each}
</dl>
