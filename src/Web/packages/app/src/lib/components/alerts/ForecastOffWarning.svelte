<script lang="ts">
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import * as Alert from "#lib/components/ui/alert/index.js";
  import { getPredictionStatus } from "#lib/api/predictions.remote.js";
  import ForecastOffNote from "#lib/components/shared/ForecastOffNote.svelte";

  interface Props {
    /** One line under a forecast condition, rather than a warning over the whole rule. */
    inline?: boolean;
  }

  let { inline = false }: Props = $props();

  // The server says which setting the forecast lacks; null while it runs or is not set up.
  const missing = $derived(getPredictionStatus({}).current?.missingSetting ?? null);
</script>

{#if missing}
  {#if inline}
    <ForecastOffNote setting={missing} class="w-full text-xs text-severity-warn" />
  {:else}
    <Alert.Root variant="warning" data-testid="rule-forecast-off">
      <TriangleAlert />
      <Alert.Description>
        <p>
          This rule uses the glucose forecast. Its forecast conditions do not work until the
          forecast is on.
        </p>
        <ForecastOffNote setting={missing} />
      </Alert.Description>
    </Alert.Root>
  {/if}
{/if}
